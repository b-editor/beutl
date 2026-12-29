using Avalonia.Threading;
using Beutl.AgentHost;
using Beutl.Agents;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.VersionControl;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Serialization;
using Beutl.Services.ComputerExports;
using Beutl.Utilities;
using Beutl.ViewModels.Dialogs;
using Microsoft.Extensions.Logging;

namespace Beutl.Services.ProjectSync;

// The projects of Beutl, those that its windows have loaded among them.
internal sealed class AppProjectSyncServices(
    LoadedProjects ledger, GlobalConfiguration configuration, SharedMediaFolderService? sharedMediaFolders, FontManager fonts, ContentHashes hashes,
    AgentThreadStore? threads = null)
    : ProjectSyncServices(fonts, hashes)
{
    private readonly ILogger _logger = Log.CreateLogger<AppProjectSyncServices>();
    private readonly GitInstallationLocator _git = new(configuration.VersionControlConfig);

    public override AgentThreadStore? Threads => threads;

    public override AgentPermissionMode ThreadPermission => AgentRuntimeConfiguration.ParsePermissionMode(configuration.AiAgentConfig.DefaultPermissionMode.Value);

    // A window that has a project, or that can keep it from being opened.
    private sealed record Window(ProjectSessionRegistry Registry, ProjectService Projects, EditorService Editors);

    public override SharedMediaFolders SharedMediaFolders => sharedMediaFolders?.Current ?? base.SharedMediaFolders;

    public override string ComputerName => RemoteControlService.DeviceName;

    public override async Task<string> GetProjectsFolderAsync()
        => await Dispatcher.UIThread.InvokeAsync(() => CreateNewProjectViewModel.GetDefaultLocation(configuration));

    public override async Task<IReadOnlyList<string>> GetProjectsAsync()
        => await Dispatcher.UIThread.InvokeAsync<IReadOnlyList<string>>(() => [.. configuration.ViewConfig.RecentProjects]);

    public override async Task AddProjectAsync(string file)
        => await Dispatcher.UIThread.InvokeAsync(() => configuration.ViewConfig.UpdateRecentProject(file));

    public override async Task RemoveProjectAsync(string file)
        => await Dispatcher.UIThread.InvokeAsync(() =>
        {
            configuration.ViewConfig.RecentProjects.Remove(file);
            configuration.ViewConfig.RecentFiles.Remove(file);
        });

    public override async Task RenameProjectAsync(string file, string renamed)
        => await Dispatcher.UIThread.InvokeAsync(
            () => DocumentRenameHelpers.UpdateRecentPathsForProjectRename(configuration.ViewConfig, file, renamed, isFolder: false));

    public override async Task LookAtWindowsAsync(string file, Action<bool> tell)
        => await Dispatcher.UIThread.InvokeAsync(
            () => tell(ledger.FindWindow(file) is { } window && ReferenceEquals(window.Find(file), window.ActiveSession.Value)));

    // The window that has the project, or else the one that the user is in.
    private Window? FindWindow(string file)
    {
        ProjectSessionRegistry? registry = ledger.FindWindow(file) ?? ledger.Current;
        return registry is not null && registry.Services.FirstOrDefault() is { Projects: { } projects, Editors: { } editors }
            ? new Window(registry, projects, editors) : null;
    }

    public override Task<bool> TryChangeAsync(string file, Func<Task> change) => Dispatcher.UIThread.InvokeAsync(async () =>
    {
        // While Beutl starts or ends, nobody keeps a window from reading the project in the middle of it.
        if (FindWindow(file) is not { } window || !await TryUnloadAsync(window, file)) return false;

        bool isDone = false;
        await window.Projects.RunExclusiveOfOpeningsAsync(async () =>
        {
            // It can have been opened again meanwhile, here or in another window.
            if (ledger.FindWindow(file) is not null || window.Registry.FindElsewhere(file) is not null) return;

            isDone = await ChangeAsync(window.Editors, file, change);
        });
        return isDone;
    });

    // A project that stays loaded after the user has left it, saved as when nothing has happened to it for a while. Not one that
    // something still works on.
    private static async Task<bool> TryUnloadAsync(Window window, string file)
    {
        if (window.Registry.Find(file) is not { } session) return true;

        EditorWorkspace workspace = window.Editors.WorkspaceFor(session);
        bool CanUnload() => !ReferenceEquals(window.Registry.ActiveSession.Value, session) && !workspace.Activity.HasActiveLeases;
        if (!CanUnload()) return false;
        if (workspace.HasUnsavedChanges && !await workspace.SaveSceneEditorsBeforeCloseAsync(workspace.TabItems, _ => false)) return false;

        return await window.Projects.TryCloseUnattendedAsync(session.Project, new ProjectService.UnattendedClose(_ => false)
        {
            CanClose = target => ReferenceEquals(target, session) && CanUnload(),
            YieldsToTransitions = true,
        });
    }

    // False when an export or something else uses the files.
    private static async Task<bool> ChangeAsync(EditorService editors, string file, Func<Task> change)
    {
        using IDisposable? reservation = editors.WorkspaceForFile(file).TryBeginWorktreeMutation();
        if (reservation is null) return false;

        if (editors.AgentWorkspaceHost is { } agents) await agents.Runtime.CloseSessionsAsync(file);
        await change();
        return true;
    }

    public override Task<bool> ReplaceAsync(string file, Func<Task<string>> change) => Dispatcher.UIThread.InvokeAsync(async () =>
    {
        if (ledger.FindWindow(file) is null) return await TryChangeAsync(file, change);
        if (FindWindow(file) is not { } window) return false;

        EditorWorkspace workspace = window.Editors.WorkspaceForFile(file);
        if (workspace.HasActiveOutputOperations || workspace.IsWorktreeMutationActive) return false;

        await using ProjectService.ProjectTransitionScope transition = await window.Projects.BeginRenameTransitionAsync(this);
        // Until the project is open again, no other window opens it.
        await transition.HoldOpeningsAsync();
        if (!transition.TryKeepFile(file) || window.Projects.Sessions.Find(file) is not { } session) return false;

        bool wasShown = ReferenceEquals(window.Projects.Sessions.ActiveSession.Value, session);
        using IDisposable? activity = wasShown ? workspace.BeginLifecycleActivity(ProjectLifecycleActivity.OpeningProject) : null;
        try
        {
            await transition.CloseSessionAsync(session);
        }
        catch (ProjectCloseAbortedException)
        {
            return false;
        }

        if (window.Projects.Sessions.Find(file) is not null) return false;

        bool isDone = false;
        string changed = file;
        try
        {
            isDone = await ChangeAsync(window.Editors, file, async () => changed = await change());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not change the files of a project. File: {File}", file);
        }

        if (wasShown) await transition.OpenProjectAsync(changed);
        return isDone;
    });

    public override void OnFilesArrived(string file, IReadOnlyList<string> files) => Dispatcher.UIThread.Post(() =>
    {
        if (ledger.FindWindow(file) is { } registry && registry.Find(file) is { } session && registry.Services.FirstOrDefault().Projects is { } projects)
            projects.ReadAgain(session, files);
    });

    public override async Task<(bool HasGit, bool HasLfs)> FindGitAsync(CancellationToken cancellationToken)
    {
        GitAvailability git = await _git.LocateAsync(cancellationToken).ConfigureAwait(false);
        return (git.State == GitAvailabilityState.Installed, git.LfsInstalled && configuration.VersionControlConfig.UseLfsWhenAvailable.Value);
    }

    public override Task<ProjectHistory?> OpenHistoryAsync(string file, CancellationToken cancellationToken)
        => ProjectHistory.OpenAsync(file, _git, static git => new GitCliRunner(git), cancellationToken);

    public override async Task<bool> IsInHistoryAsync(string file, CancellationToken cancellationToken)
    {
        string folder = Path.GetDirectoryName(file)!;
        try
        {
            using var discovery = new GitCliVersionControlService(_git, repository: null, watcher: null, static git => new GitCliRunner(git));
            if ((await discovery.GetAvailabilityAsync(cancellationToken).ConfigureAwait(false)).State != GitAvailabilityState.Installed
                || await discovery.DiscoverRepositoryAsync(folder, cancellationToken).ConfigureAwait(false) is not { } repository)
                return false;

            using var versions = new GitCliVersionControlService(_git, repository, watcher: null, static git => new GitCliRunner(git));
            string[] documents = [.. ProjectReader.FindDocuments(file, this).Select(document => Path.GetRelativePath(folder, document))];
            return await versions.HasCommittedAsync(documents, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && !ExceptionHelpers.ContainsFatalFailure(ex))
        {
            _logger.LogWarning(ex, "Could not find out whether a project is in its version history. File: {File}", file);
            return false;
        }
    }
}
