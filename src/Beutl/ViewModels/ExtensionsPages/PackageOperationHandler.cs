using Beutl.Api;
using Beutl.Api.Objects;
using Beutl.Api.Services;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.VersionControl;
using Beutl.Logging;
using Beutl.Services;
using Beutl.Services.StartupTasks;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NuGet.Packaging;
using NuGet.Packaging.Core;
using NuGet.Versioning;
using Reactive.Bindings;

namespace Beutl.ViewModels.ExtensionsPages;

internal class PackageOperationHandler
{
    private static readonly ILogger s_logger = Log.CreateLogger<PackageOperationHandler>();

    // Work that a close of the project ends by itself. Any other means that somebody is at work on the project.
    private static readonly SessionActivityKind[] s_endsWithTheProject =
    [
        SessionActivityKind.ProjectFileWrite,
        SessionActivityKind.AutoSave,
        SessionActivityKind.MediaFingerprints,
        SessionActivityKind.VersionControl,
        SessionActivityKind.IdleUnload,
    ];

    private readonly BeutlApiApplication _app;
    private readonly InstalledPackageRepository _installedPackageRepository;
    private readonly PackageChangesQueue _queue;
    private readonly PackageManager _packageManager;
    private readonly PackageInstaller _packageInstaller;

    private readonly EditorService _editorService;
    private readonly INotificationService? _notifications;
    internal INotificationService Notifications =>
        _notifications ?? _editorService.AppServices.GetRequiredService<INotificationService>();
    private readonly ProjectService _projectService;

    // For the window of the services, whose projects close before packages change. The startup belongs to no window, and
    // gives the notifications of the application.
    public PackageOperationHandler(
        BeutlApiApplication app,
        EditorService editorService,
        ProjectService projectService,
        INotificationService? notifications = null
    )
    {
        _notifications = notifications;
        _app = app;
        _installedPackageRepository = app.GetResource<InstalledPackageRepository>();
        _queue = app.GetResource<PackageChangesQueue>();
        _packageManager = app.GetResource<PackageManager>();
        _packageInstaller = app.GetResource<PackageInstaller>();
        _editorService = editorService;
        _projectService = projectService;
    }

    public InstalledPackageRepository InstalledPackageRepository => _installedPackageRepository;

    public PackageChangesQueue Queue => _queue;

    // Called before installed extensions load and projects reopen. Activation publishes the new
    // registration only after the extension has loaded, so a failure leaves the old version available.
    internal async Task<bool> TryApplyStagedExtensionUpdateAsync(
        PackageIdentity installed,
        NuGetVersion host,
        Func<Task> loadPreceding
    )
    {
        UpdateConfig policy = _editorService.AppServices.GetRequiredService<GlobalConfiguration>().UpdateConfig;
        if (!policy.ShouldUpdateExtensions(true))
            return false;
        using var lifetime = _app.CreateLifetimeLinkedTokenSource(default);
        CancellationToken token = lifetime.Token;
        try
        {
            if (
                PackageInstaller.FindStagedExtensionUpdate(installed, host, policy.ShouldUpdateExtensions(false))
                is not { } update
            )
                return false;
            await loadPreceding();
            using var lease = await _app.Lock.LockAsync(token);
            if (
                !_installedPackageRepository.ExistsPackage(installed)
                || !_queue.AllowsUpdate(installed, update.Package.Version)
            )
                return false;
            if (
                !await _packageInstaller.ResolveStagedExtensionAsync(update, token)
                || !policy.ShouldUpdateExtensions(update.WithAppUpdate)
            )
                return false;
            try
            {
                await ActivateInstalledPackageAsync(update.Package, token);
            }
            catch (PackageApiMismatchException)
            {
                _packageInstaller.RejectStagedExtensionUpdate(installed, update.Package, host);
                // The package tools would install it, and it would fail the same check on the next launch.
                _queue.Remove(update.Package, PackageChangesQueue.EventType.Install);
                await DeleteVersionFilesAsync([update.Package], s_logger);
                throw;
            }
            // An update the user queued is done with this one.
            _queue.Cancel(installed.Id);
            await DeleteVersionFilesAsync([installed], s_logger);
            return true;
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            s_logger.LogWarning(ex, "Could not apply the staged update of {Package}.", installed.Id);
            if (ex is PackageApiMismatchException mismatch)
                AfterLoadingExtensionsTask.ShowMismatch(Notifications, ExtensionsStrings.PackageNotUpdated, mismatch);
            else
                Notifications.ShowWarning(
                    string.Format(
                        ExtensionsStrings.PackageNotUpdated,
                        PackageDisplayNames.Default.GetName(installed.Id)
                    ),
                    ex.Message
                );
            return false;
        }
    }

    public async Task DownloadAndLoadPackage(
        Release release,
        PackageIdentity packageId,
        CancellationToken cancellationToken
    )
    {
        using var lifetime = _app.CreateLifetimeLinkedTokenSource(cancellationToken);
        cancellationToken = lifetime.Token;
        await _packageInstaller
            .TrackInstallOperationWithShutdownFallbackAsync(
                async () =>
                {
                    PackageInstallContext context = await _packageInstaller
                        .PrepareForInstall(release, force: true, cancellationToken)
                        .ConfigureAwait(false);
                    await DownloadVerifyAndActivateAsync(context, packageId, cancellationToken).ConfigureAwait(false);
                },
                () => _queue.InstallQueue(packageId)
            )
            .ConfigureAwait(false);
    }

    public async Task DownloadAndLoadPackage(PackageIdentity packageId, CancellationToken cancellationToken)
    {
        using var lifetime = _app.CreateLifetimeLinkedTokenSource(cancellationToken);
        cancellationToken = lifetime.Token;
        await _packageInstaller
            .TrackInstallOperationWithShutdownFallbackAsync(
                async () =>
                {
                    PackageInstallContext context = _packageInstaller.PrepareForInstall(
                        packageId.Id,
                        packageId.Version.ToString(),
                        force: true,
                        cancellationToken
                    );
                    await DownloadVerifyAndActivateAsync(context, packageId, cancellationToken).ConfigureAwait(false);
                },
                () => _queue.InstallQueue(packageId)
            )
            .ConfigureAwait(false);
    }

    private async Task DownloadVerifyAndActivateAsync(
        PackageInstallContext context,
        PackageIdentity packageId,
        CancellationToken cancellationToken
    )
    {
        await _packageInstaller
            .DownloadPackageFile(context, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        await _packageInstaller.VerifyPackageFile(context, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!context.HashVerified)
            throw new InvalidDataException("The package hash could not be verified.");
        await _packageInstaller.ResolveDependencies(context, null, cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await ActivateInstalledPackageAsync(packageId, cancellationToken).ConfigureAwait(false);
        }
        catch (PackageApiMismatchException)
        {
            // The version would fail the same check again, so neither it nor its download is kept.
            await DeleteVersionFilesAsync([packageId], s_logger);
            DeleteDownload(context.NuGetPackageFile);
            throw;
        }
    }

    // A download left in the local source would be listed as a local package.
    private static void DeleteDownload(string? file)
    {
        try
        {
            if (file is not null)
                File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            s_logger.LogWarning(ex, "Failed to remove the download {File}.", file);
        }
    }

    // Installs right away, or queues the install for the next launch when that fails. Cancellation of
    // cancellationToken is rethrown instead of being queued.
    public Task InstallOrQueueAsync(
        Release release,
        PackageIdentity packageId,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        return InstallOrQueueCoreAsync(
            () => DownloadAndLoadPackage(release, packageId, cancellationToken),
            packageId,
            PackageDisplayNames.Default.GetName(packageId.Id),
            logger,
            cancellationToken
        );
    }

    public Task InstallOrQueueAsync(LocalPackage package, ILogger logger, CancellationToken cancellationToken)
    {
        var packageId = new PackageIdentity(package.Name, new NuGetVersion(package.Version));
        return InstallOrQueueCoreAsync(
            () => DownloadAndLoadPackage(packageId, cancellationToken),
            packageId,
            PackageDisplayNames.Default.GetName(package),
            logger,
            cancellationToken
        );
    }

    private async Task InstallOrQueueCoreAsync(
        Func<Task> downloadAndLoad,
        PackageIdentity packageId,
        string displayName,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await downloadAndLoad();
            PackageNotifications.Installed(Notifications, displayName);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (PackageApiMismatchException mismatch)
        {
            logger.LogWarning(mismatch, "The package was not installed.");
            AfterLoadingExtensionsTask.ShowMismatch(Notifications, ExtensionsStrings.PackageNotInstalled, mismatch);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Immediate install failed, falling back to queue.");
            _queue.InstallQueue(packageId);
            PackageNotifications.ScheduledInstallation(Notifications, displayName);
        }
    }

    // Replaces the installed version, or queues the update for the next launch when that fails.
    // downloadAndLoad runs after the old version has been unloaded. It installs the new version next
    // to the old one and activates it; only then are the old version's files removed, so a failed
    // download, verification or activation leaves the old version installed.
    public async Task UpdateOrQueueAsync(
        string packageName,
        PackageIdentity packageId,
        Func<CancellationToken, Task> downloadAndLoad,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        // Activation replaces the old registration, so note now which versions it replaces.
        PackageIdentity[] oldVersions =
        [
            .. _installedPackageRepository.GetLocalPackages(packageName).Where(version => !version.Equals(packageId)),
        ];
        LocalPackage[] loaded = _packageManager.FindLoadedPackage(packageName);
        string displayName = PackageDisplayNames.Default.GetName(packageName);
        try
        {
            if (!await UnloadPackages(packageName))
            {
                throw new InvalidOperationException($"Package '{packageName}' could not be unloaded safely.");
            }

            await downloadAndLoad(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The old version is still installed, so there is nothing to queue.
            await LoadAgainAsync(loaded, logger);
            throw;
        }
        catch (PackageApiMismatchException mismatch)
        {
            logger.LogWarning(mismatch, "The package was not updated.");
            await LoadAgainAsync(loaded, logger);
            AfterLoadingExtensionsTask.ShowMismatch(Notifications, ExtensionsStrings.PackageNotUpdated, mismatch);
            return;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Immediate update failed, falling back to queue.");
            // The update only happens at the next launch, so the old version serves until then.
            await LoadAgainAsync(loaded, logger);
            _queue.InstallQueue(packageId);
            PackageNotifications.ScheduledUpdate(Notifications, displayName);
            return;
        }

        await DeleteVersionFilesAsync(oldVersions, logger);
        PackageNotifications.Updated(Notifications, displayName);
    }

    // Loads the versions that an abandoned update unloaded from their files, as the next launch would.
    private async Task LoadAgainAsync(IEnumerable<LocalPackage> unloaded, ILogger logger)
    {
        foreach (LocalPackage old in unloaded)
        {
            // An unload that was not safe keeps the package registered until the next launch, and a copy loaded
            // beside it would share what it still holds.
            if (_packageManager.FindLoadedPackage(old.Name).Contains(old))
                continue;

            try
            {
                using PackageFolderReader reader = new(old.InstalledPath!);
                var package = new LocalPackage(reader.NuspecReader) { InstalledPath = old.InstalledPath };
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => _packageManager.Load(package));
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to load {PackageId} {PackageVersion} again.", old.Name, old.Version);
            }
        }
    }

    internal async Task ActivateInstalledPackageAsync(
        PackageIdentity packageId,
        CancellationToken cancellationToken,
        bool loadExtension = true,
        bool allowReplacement = true
    )
    {
        LocalPackage localPackage = PackageManager.ReadInstalledPackage(packageId)
            ?? throw new InvalidOperationException(
                $"Package '{packageId}' was not found under the install directory after installation."
            );

        bool isExtension = localPackage.Tags.GetPackageKind() == PackageKind.Extension;
        if (isExtension && !loadExtension)
        {
            await Task.Run(() => _packageManager.CheckInstalledExtensionCompatibility(localPackage), cancellationToken)
                .ConfigureAwait(false);
        }
        var deployment = await Task.Run(
                () => _packageInstaller.PrepareDataPackage(localPackage, cancellationToken),
                cancellationToken
            )
            .ConfigureAwait(false);
        try
        {
            await Avalonia
                .Threading.Dispatcher.UIThread.InvokeAsync<Task>(
                    async () =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        bool extensionLoaded = false;
                        try
                        {
                            // Extension hooks and repository observers run outside the payload gate.
                            // A failed load leaves the old payload untouched; failed publication or
                            // persistence unloads this newly loaded extension in the catch below.
                            if (
                                isExtension
                                && loadExtension
                                && !_packageManager
                                    .FindLoadedPackage(localPackage.Name)
                                    .Any(package =>
                                        !package.SideLoad
                                        && StringComparer.OrdinalIgnoreCase.Equals(
                                            package.Version,
                                            localPackage.Version
                                        )
                                    )
                            )
                            {
                                _packageManager.Load(localPackage);
                                extensionLoaded = true;
                            }
                            Action? notify = null;
                            deployment.Commit(
                                () =>
                                    notify = _installedPackageRepository.UpgradePackagesAndDeferNotifications(
                                        packageId,
                                        allowReplacement
                                    ),
                                allowReplacement
                                    ? null
                                    : () => _installedPackageRepository.RequireNoReplacement(packageId)
                            );
                            notify!();
                        }
                        catch (Exception failure)
                        {
                            if (extensionLoaded)
                            {
                                try
                                {
                                    if (!await _packageManager.Unload(localPackage))
                                        throw new InvalidOperationException(
                                            "The unregistered extension could not be unloaded."
                                        );
                                }
                                catch (Exception cleanup)
                                {
                                    throw new AggregateException(
                                        "Package registration and extension cleanup failed.",
                                        failure,
                                        cleanup
                                    );
                                }
                            }
                            throw;
                        }
                    },
                    Avalonia.Threading.DispatcherPriority.Default,
                    cancellationToken
                )
                .GetTask()
                .Unwrap()
                .ConfigureAwait(false);
        }
        finally
        {
            await Task.Run(deployment.Dispose).ConfigureAwait(false);
        }
    }

    public async ValueTask<bool> UnloadPackages(string packageName)
    {
        bool result = true;
        foreach (LocalPackage pkg in _packageManager.FindLoadedPackage(packageName))
        {
            result &= await _packageManager.Unload(pkg);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();

        return result;
    }

    // Returns false when part of the uninstall was queued for the next launch.
    public async Task<bool> UnloadAndUninstallAsync(string packageName)
    {
        if (!await UnloadPackages(packageName))
        {
            throw new Exception(
                "Failed to unload the package. It may still be in use. Uninstallation has been scheduled."
            );
        }

        return await UninstallWithFallbackAsync(packageName);
    }

    public async Task UninstallOrQueueAsync(
        string packageName,
        ReactivePropertySlim<bool> isBusy,
        ReactivePropertySlim<string?> statusText,
        string? activityName,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        using Activity? activity = activityName is null ? null : Telemetry.StartActivity(activityName);
        string displayName = PackageDisplayNames.Default.GetName(packageName);

        try
        {
            isBusy.Value = true;
            using IDisposable? projectsHeld = await CloseProjectsAsync(cancellationToken);
            if (projectsHeld is null)
                return;

            statusText.Value = ExtensionsStrings.Uninstalling;

            using var lease = await _app.Lock.LockAsync(cancellationToken);
            if (!await EnsureProjectStillClosed(projectsHeld))
                return;

            if (await UnloadAndUninstallAsync(packageName))
            {
                PackageNotifications.Uninstalled(Notifications, displayName);
            }
            else
            {
                PackageNotifications.ScheduledUninstallation(Notifications, displayName);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception e)
        {
            activity?.SetStatus(ActivityStatusCode.Error);
            logger.LogWarning(e, "Immediate uninstall failed, falling back to queue.");
            QueueUninstallAll(packageName);
            PackageNotifications.ScheduledUninstallation(Notifications, displayName);
        }
        finally
        {
            statusText.Value = null;
            isBusy.Value = false;
        }
    }

    // Removes versions that are no longer used. One that cannot be removed only leaves files behind for a later clean-up.
    private async Task DeleteVersionFilesAsync(IEnumerable<PackageIdentity> versions, ILogger logger)
    {
        foreach (PackageIdentity item in versions)
        {
            try
            {
                string directory = Helper.ResolveInstalledDirectory(item);
                if (Directory.Exists(directory))
                {
                    PackageUninstallContext ctx = _packageInstaller.PrepareForUninstall(directory);
                    await _packageInstaller.UninstallAsync(ctx, new Progress<double>());
                }
                else
                {
                    _packageInstaller.ClearStagedExtensionUpdates(item);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to remove {PackageId} {PackageVersion}.", item.Id, item.Version);
            }
        }
    }

    public async Task<bool> UninstallWithFallbackAsync(string packageName)
    {
        bool hasFallback = false;
        foreach (PackageIdentity item in _installedPackageRepository.GetLocalPackages(packageName))
        {
            try
            {
                string directory = Helper.ResolveInstalledDirectory(item);
                if (Directory.Exists(directory))
                {
                    var ctx = _packageInstaller.PrepareForUninstall(directory);
                    await _packageInstaller.UninstallAsync(ctx, new Progress<double>());

                    if (ctx.FailedPackages is { Count: > 0 })
                    {
                        _queue.UninstallQueue(item);
                        hasFallback = true;
                    }
                }
                else
                {
                    // The extracted package is already gone, but a data package's payload
                    // lives outside it and still has to be removed.
                    if (!_packageInstaller.UninstallDataPackage(item.Id))
                    {
                        _queue.UninstallQueue(item);
                        hasFallback = true;
                    }
                    else
                    {
                        _installedPackageRepository.RemovePackage(item);
                    }
                }
            }
            catch (Exception ex)
            {
                s_logger.LogWarning(ex, "Immediate uninstall failed for {PackageId}, falling back to queue.", item.Id);
                _queue.UninstallQueue(item);
                hasFallback = true;
            }
        }

        return !hasFallback;
    }

    public void QueueUninstallAll(string packageName)
    {
        foreach (PackageIdentity item in _installedPackageRepository.GetLocalPackages(packageName))
        {
            _queue.UninstallQueue(item);
        }
    }

    // Closes every loaded project for a change of a package (EnsureProjectClosed), and keeps every window from opening one
    // until the returned handle is disposed, which is once the change is done, whatever came of it. Null when a project stays
    // open, and nothing is held back then.
    public async Task<IDisposable?> CloseProjectsAsync(CancellationToken cancellationToken)
    {
        LoadedProjects ledger = _projectService.Sessions.Ledger;
        while (await EnsureProjectClosed())
        {
            // Not before they are closed: a window can wait for the hold in the middle of a transition, which its projects
            // would wait for to close.
            IDisposable hold = await ledger.HoldEveryOpeningAsync(cancellationToken);
            if (!ledger.Sessions.Any())
                return hold;

            // A window has opened one in between.
            hold.Dispose();
        }

        return null;
    }

    // Called once the change has waited for the lock of the package operations. The hold leaves a single window alone, so it
    // can have opened a project meanwhile, and unloading must not race it.
    public async Task<bool> EnsureProjectStillClosed(IDisposable hold)
    {
        if (_projectService.Sessions.Sessions.Count == 0)
            return true;

        // Should another window have come since, closing the project could wait for a transition that waits for the hold.
        hold.Dispose();
        return await EnsureProjectClosed();
    }

    // Closes every loaded project before packages change, those in the background and those of the other windows too.
    // The dialog asks only about the active project, the one the editor of this window shows, and names those of the other
    // windows.
    public async Task<bool> EnsureProjectClosed()
    {
        Project? expectedProject = _projectService.CurrentProject.Value;
        if (expectedProject is null)
            return await CloseOtherProjectsAsync(null, savesActiveProject: false);

        var dialog = new FAContentDialog
        {
            Title = ExtensionsStrings.PackageInstaller,
            Content = GetCloseConfirmation(),
            PrimaryButtonText = Strings.OK,
            SecondaryButtonText = ExtensionsStrings.PackageInstaller_SaveAndClose,
            CloseButtonText = Strings.Cancel,
            DefaultButton = FAContentDialogButton.Secondary,
        };

        return await HandleProjectCloseChoice(await ShowDialogAsync(dialog), expectedProject);
    }

    // In the window of the services, or in the extensions over it.
    internal Task<FAContentDialogResult> ShowDialogAsync(FAContentDialog dialog) => dialog.ShowForAsync(_editorService);

    internal async Task<bool> HandleProjectCloseChoice(FAContentDialogResult result, Project expectedProject)
    {
        ArgumentNullException.ThrowIfNull(expectedProject);
        if (result is not (FAContentDialogResult.Primary or FAContentDialogResult.Secondary))
            return false;

        // The other projects close first, so one that cannot close leaves the active project open.
        if (
            !await CloseOtherProjectsAsync(
                expectedProject,
                savesActiveProject: result == FAContentDialogResult.Secondary
            )
        )
        {
            return false;
        }

        if (result == FAContentDialogResult.Secondary)
        {
            IProjectFileWriteLease? fileWrite = null;
            IDisposable? editorSuspension = null;
            try
            {
                fileWrite = await _editorService.BeginProjectFileWriteAsync(CancellationToken.None);
                if (!ReferenceEquals(_projectService.CurrentProject.Value, expectedProject))
                {
                    return false;
                }

                editorSuspension = _editorService.SuspendEditors();
                if (!await SaveAll(expectedProject, fileWrite))
                {
                    return false;
                }

                fileWrite.Dispose();
                fileWrite = null;
                return await _projectService.TryCloseProjectAsync(
                    expectedProject,
                    ProjectService.ProjectCloseIntent.SaveChanges
                );
            }
            finally
            {
                fileWrite?.Dispose();
                editorSuspension?.Dispose();
            }
        }

        return await _projectService.TryCloseProjectAsync(
            expectedProject,
            ProjectService.ProjectCloseIntent.DiscardChanges
        );
    }

    private string GetCloseConfirmation()
    {
        ProjectSessionRegistry own = _projectService.Sessions;
        string[] others = [.. own.Ledger.GetProjectsOfOthers(own).Select(GetDisplayName)];
        return others.Length == 0
            ? ExtensionsStrings.PackageInstaller_CloseProjectConfirmation
            : $"{ExtensionsStrings.PackageInstaller_CloseProjectConfirmation}\n\n"
                + $"{ExtensionsStrings.PackageInstaller_ProjectsOfOtherWindows}\n{string.Join('\n', others)}";
    }

    private static string GetDisplayName(Project project) =>
        project.Uri is { IsFile: true } uri ? Path.GetFileNameWithoutExtension(uri.LocalPath) : project.Name.Value;

    // Closes every loaded project but the active one. The projects of the other windows are on screen there, so none
    // closes unless all can: they are checked and saved first, and so is the active one when the user wants it saved,
    // as it would otherwise fail to save once the others have closed. Those in the background, of any window, then
    // close before them.
    private async Task<bool> CloseOtherProjectsAsync(Project? activeProject, bool savesActiveProject)
    {
        LoadedProjects ledger = _projectService.Sessions.Ledger;
        ProjectSessionRegistry own = _projectService.Sessions;
        (ProjectService Projects, EditorService Editors, ProjectSession Session)[] others =
        [
            .. from services in ledger.GetServicesOfOthers(own)
            from session in services.Projects.Sessions.Sessions
            orderby ReferenceEquals(session, services.Projects.Sessions.ActiveSession.Value)
            select (services.Projects, services.Editors, session),
        ];
        if (others.Length != 0 || ledger.IsOpeningElsewhere(own))
        {
            if (!ReferenceEquals(_projectService.CurrentProject.Value, activeProject))
                return false;

            foreach ((ProjectService projects, EditorService editors, ProjectSession session) in others)
            {
                if (IsAtWork(projects, editors, session))
                {
                    ReportBusyProject(session);
                    return false;
                }
            }

            if (ledger.IsOpeningElsewhere(own))
            {
                ReportBusyProject(null);
                return false;
            }

            foreach ((_, EditorService editors, ProjectSession session) in others)
            {
                // Tells the user itself which project could not be saved.
                EditorWorkspace workspace = editors.WorkspaceFor(session);
                if (!await workspace.SaveSceneEditorsBeforeCloseAsync(workspace.TabItems))
                    return false;
            }

            if (
                savesActiveProject
                && activeProject is not null
                && (
                    !await _editorService.SaveSceneEditorsBeforeCloseAsync(_editorService.TabItems.ToArray())
                    || !await TrySaveFilesAsync(activeProject)
                )
            )
            {
                return false;
            }
        }

        if (!await CloseBackgroundProjectsAsync(activeProject))
            return false;

        foreach ((ProjectService projects, EditorService editors, ProjectSession session) in others)
        {
            // The user can have gone back to it since the check above.
            bool busy = false;
            bool closed = await projects.TryCloseUnattendedAsync(
                session.Project,
                new ProjectService.UnattendedClose(_ => true)
                {
                    CanClose = target => !(busy = IsAtWork(editors, target)),
                }
            );
            if (closed || projects.Sessions.Find(session.Project) is null)
                continue;

            if (busy)
                ReportBusyProject(session);
            return false;
        }

        return !ledger.IsOpeningElsewhere(own) && !ledger.GetProjectsOfOthers(own).Any();
    }

    // SaveAll writes the project file too, and one that cannot be written has to be found before another project closes.
    private async Task<bool> TrySaveFilesAsync(Project project)
    {
        try
        {
            using IProjectFileWriteLease fileWrite = await _editorService
                .WorkspaceFor(project)
                .BeginProjectFileWriteAsync(CancellationToken.None);
            // The wait can span a version-control operation, which replaces the files and opens the project from them again.
            if (!ReferenceEquals(_projectService.CurrentProject.Value, project))
                return false;

            if (await _editorService.SaveProjectFilesAsync(project, CancellationToken.None))
                return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            s_logger.LogError(
                ex,
                "Failed to save the project before the other projects close for a package operation."
            );
        }

        Notifications.ShowError(GetDisplayName(project), MessageStrings.FileSaveException);
        return false;
    }

    // Whether the user or an agent is at work on a project of another window, who is not asked whether it may close.
    private static bool IsAtWork(ProjectService projects, EditorService editors, ProjectSession session) =>
        projects.CurrentTransition is not null || IsAtWork(editors, session);

    private static bool IsAtWork(EditorService editors, ProjectSession session)
    {
        EditorWorkspace workspace = editors.WorkspaceFor(session);
        return workspace.Activity.CountExcept(s_endsWithTheProject) != 0
            || workspace.TabItems.Any(item =>
                item.Context.Value?.GetService(typeof(HistoryManager)) is HistoryManager { IsEditing: true }
            );
    }

    private void ReportBusyProject(ProjectSession? session) =>
        Notifications.ShowWarning(
            session?.FilePath is { } file ? Path.GetFileNameWithoutExtension(file) : ExtensionsStrings.PackageInstaller,
            Strings.Output_WorkspaceBusy
        );

    // Closes the projects loaded in the background, saving their edits as an idle unload does, so the user is asked only
    // about the active project, activeProject. Nothing closes once activeProject is no longer the active one, and a
    // project that becomes active meanwhile is left to the user. False when one of them stays loaded.
    private async Task<bool> CloseBackgroundProjectsAsync(Project? activeProject)
    {
        foreach (ProjectSession session in _projectService.Sessions.Sessions.ToArray())
        {
            if (!ReferenceEquals(_projectService.CurrentProject.Value, activeProject))
                return false;
            if (ReferenceEquals(session.Project, activeProject))
                continue;

            bool closed = await _projectService.TryCloseUnattendedAsync(
                session.Project,
                new ProjectService.UnattendedClose(_ => true)
                {
                    CanClose = target => !ReferenceEquals(_projectService.Sessions.ActiveSession.Value, target),
                }
            );
            if (!closed && _projectService.Sessions.Find(session.Project) is not null)
                return false;
        }

        return true;
    }

    private async Task<bool> SaveAll(Project project, IProjectFileWriteLease fileWrite)
    {
        try
        {
            IProjectVersionControlSession? versionControlSession = _editorService.ProjectVersionControlSession;
            if (!await _editorService.SaveProjectFilesAsync(project, CancellationToken.None))
            {
                return false;
            }

            if (
                !ReferenceEquals(_projectService.CurrentProject.Value, project)
                || !ReferenceEquals(_editorService.ProjectVersionControlSession, versionControlSession)
            )
            {
                return false;
            }

            if (versionControlSession is not null)
            {
                await versionControlSession.NotifySavedAsync(fileWrite);
            }

            return ReferenceEquals(_projectService.CurrentProject.Value, project)
                && ReferenceEquals(_editorService.ProjectVersionControlSession, versionControlSession);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            s_logger.LogError(ex, "Failed to save the project before a package operation.");
            return false;
        }
    }

    public void Cancel(string packageName)
    {
        _queue.Cancel(packageName);
    }

    // Quits Beutl so the scheduled changes are applied right away; the package tools then offer to start it.
    // Without the runtime of the application, as in a test, there is nothing to quit.
    public async Task RestartAsync()
    {
        try
        {
            if (_editorService.AppServices.GetService<AppRuntime>() is { } runtime)
                await runtime.RestartAsync();
        }
        catch (Exception e)
        {
            await e.Handle(Notifications);
            s_logger.LogError(e, "Failed to restart Beutl.");
        }
    }
}
