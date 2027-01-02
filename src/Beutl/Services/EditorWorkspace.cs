using Avalonia.Threading;
using Beutl.Editor;
using Beutl.Editor.VersionControl;
using Beutl.Logging;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.Services;

// The editor state of one project, as an editor service holds it: the reservation of the project's files, the slow
// work shown over its editors, its running outputs, its tabs while the project is in the background, and the
// version control tracking it. An editor service keeps one workspace per project file, so a session's editor state
// is keyed by the editor service and the project's file, and it outlives a version-control operation that closes and
// reopens the project. Work on one project neither waits for, suspends nor covers the editors of another.
internal sealed partial class EditorWorkspace : IOutputOperationLeaseProvider, IProjectFileWriteAdmission
{
    private readonly ILogger _logger = Log.CreateLogger<EditorWorkspace>();
    private readonly ReactivePropertySlim<IProjectVersionControlService?> _projectVersionControlService = new();

    internal EditorWorkspace(EditorService owner, string? projectFile)
    {
        Owner = owner;
        ProjectFile = projectFile;
        _projectDirectory = projectFile is not null && Path.GetDirectoryName(projectFile) is { Length: > 0 } directory
            ? CanonicalFolder(directory)
            : null;
        LifecycleActivity = _lifecycleActivity.ToReadOnlyReactivePropertySlim();
        // The last lease on an unloaded project's work can be what kept its workspace.
        Activity = new SessionActivityTracker(idle: () =>
        {
            if (Project.Value is null)
                Owner.ScheduleWorkspaceRelease();
        });
        ProjectVersionControlService = _projectVersionControlService.ToReadOnlyReactivePropertySlim();
    }

    internal EditorService Owner { get; }

    // The project file the workspace belongs to; null for the editor service's own workspace, which holds the work
    // that concerns no loaded project, such as creating one.
    internal string? ProjectFile { get; }

    // The work running for the project's session: outputs, reservations, slow lifecycle work, auto-saves, version
    // control, agents and playback each hold a lease while they run.
    internal SessionActivityTracker Activity { get; }

    private readonly ReactivePropertySlim<Project?> _project = new();
    private ProjectAssetCoordinator? _projectAssets;
    private ProjectMediaUse? _mediaUse;

    // The loaded model of the project file, or null while none is loaded. A version-control operation that closes
    // and reopens the project changes it to the reopened model.
    internal IReadOnlyReactiveProperty<Project?> Project => _project;

    internal void RefreshProject(ProjectSessionRegistry sessions)
    {
        _project.Value = ProjectFile is { } file ? sessions.Find(file)?.Project : null;
        if (ProjectFile is { } closed && sessions.Find(closed) is null) VideoRanges.Clear();
    }

    // The parts of video files that were chosen while the project is open.
    internal Beutl.Editor.Services.VideoFileRanges VideoRanges { get; } = new();

    private ProjectColorPaletteHost? _colorPalettes;

    // The project's color palettes, which the color pickers show while the project is the active one.
    internal ProjectColorPaletteHost? ColorPalettes
        => ProjectFile is null ? null : _colorPalettes ??= new ProjectColorPaletteHost(this);

    // The project's assets, for the file browsers of its editors.
    internal ProjectAssetCoordinator? ProjectAssets
        => ProjectFile is null ? null : _projectAssets ??= Owner.ProjectAssetsFactory?.Invoke(this);

    // The media that the scenes of the project use, for the file browsers of its editors.
    internal ProjectMediaUse? MediaUse => ProjectFile is null ? null : _mediaUse ??= new ProjectMediaUse(this);

    // The tabs of the project while another one is active, or null while it is active or has none put aside.
    internal EditorService.InactiveTabSet? InactiveTabs { get; set; }

    // The version control tracking the project for this editor service. One coordinator claims it when the project
    // first becomes active and keeps it until the project closes.
    internal IProjectVersionControlCoordinator? VersionControl { get; set; }

    internal IProjectVersionControlSession? VersionControlSession => VersionControl as IProjectVersionControlSession;

    // What the version control tracking the project shows of it.
    internal IReadOnlyReactiveProperty<IProjectVersionControlService?> ProjectVersionControlService { get; }

    internal void PublishProjectVersionControlService(IProjectVersionControlService? service)
    {
        _projectVersionControlService.Value = service;
        Owner.RefreshProjectVersionControlService(this);
    }

    private string? _canonicalFile;

    internal bool IsAt(string file)
        => string.Equals(ProjectFile, file, StringComparison.Ordinal)
           || ProjectFile is not null && IsAtCanonical(ProjectSession.Canonicalize(file));

    // Whether canonical, a resolved path, is the project file, which is resolved once.
    internal bool IsAtCanonical(string canonical)
        => ProjectFile is { } path
           && string.Equals(_canonicalFile ??= ProjectSession.Canonicalize(path), canonical, StringComparison.Ordinal);

    // The tabs of the project: those put aside, or the open ones while the project is the active one.
    internal EditorTabItem[] TabItems => Owner.GetTabItems(this);

    // Whether a scene editor of the project has edits not yet written to its files, open or put aside. Read on the
    // UI thread.
    internal bool HasUnsavedChanges
    {
        get
        {
            Dispatcher.UIThread.VerifyAccess();
            return TabItems.Select(item => item.Context.Value)
                .OfType<EditViewModel>()
                .Any(editor => !editor.IsDisposingOrDisposed && editor.HasUnsavedSceneChanges);
        }
    }

    // Nothing holds the workspace, so the editor service can let it go once its project is unloaded.
    // Every reservation, lifecycle activity and running output holds a lease; one added without a lease belongs here.
    internal bool IsIdle => InactiveTabs is null && VersionControl is null && !Activity.HasActiveLeases;

    /// <summary>
    /// Disables the editors of this project until the returned handle is disposed; the editors of other projects
    /// stay usable.
    /// </summary>
    /// <remarks>
    /// A version-control transition holds this from before its pre-transition save until the
    /// project is closed. Releasing it earlier would let the user edit while the cycle awaits Git,
    /// and those edits would land after the safety snapshot and be discarded by the close.
    /// Suspensions share a per-context reference count with output execution, so they can complete
    /// in any order without re-enabling an editor still owned by another operation.
    /// </remarks>
    internal IDisposable SuspendEditors() => Owner.SuspendEditors(TabItems);

    // Resolves once no editor of this project has an edit session, so a transition waits for the user's gesture to end.
    internal Task WaitForEditSessionsAsync() => EditorService.WaitForEditSessionsAsync(TabItems);

    // Saves the scene editors of items that hold unsaved edits, which belong to this project, before their tabs close.
    // A failure is shown to the user unless reportFailure, given the exception on the UI thread, returns false.
    internal async Task<bool> SaveSceneEditorsBeforeCloseAsync(
        IEnumerable<EditorTabItem> items, Func<Exception, bool>? reportFailure = null)
    {
        if (!Dispatcher.UIThread.CheckAccess())
            return await Dispatcher.UIThread.InvokeAsync(() => SaveSceneEditorsBeforeCloseAsync(items, reportFailure));

        // Git transitions already saved or deliberately discarded these models. Writing them during
        // teardown would overwrite the checked-out files. Disposal itself remains a discard operation.
        if (IsWorktreeMutationActive)
            return true;

        EditViewModel[] editors = items.Select(item => item.Context.Value)
            .OfType<EditViewModel>()
            .Where(editor => !editor.IsDisposingOrDisposed && editor.Scene.Uri is not null)
            .ToArray();
        if (editors.Length == 0)
            return true;

        // What has been said until now belongs into the scene.
        foreach (EditViewModel editor in editors)
        {
            if (editor.GetService<Beutl.Editor.Components.Narration.NarrationSession>() is { } narration) await narration.StopAsync();
        }

        using IDisposable suspension = SuspendEditors();
        try
        {
            using IProjectFileWriteLease fileWrite = await BeginProjectFileWriteAsync(CancellationToken.None);
            foreach (EditViewModel editor in editors)
            {
                // A transition can have retired a captured editor while this writer waited.
                if (editor.IsDisposingOrDisposed)
                    continue;

                editor.HistoryManager.FlushPendingMutations();
                editor.HistoryManager.Commit();
                // An unedited copy writes nothing: another loaded project can have saved a scene both contain since.
                if (!editor.HasUnsavedSceneChanges)
                    continue;

                await editor.FlushMediaFingerprintsAsync();
                if (!await editor.SaveInReservedWorkspaceAsync())
                    throw new IOException(MessageStrings.FileSaveException);
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save an editor before closing it.");
            if (reportFailure?.Invoke(ex) ?? true)
                Owner.AppServices.GetRequiredService<INotificationService>().ShowError(DisplayName, MessageStrings.FileSaveException);
            return false;
        }
    }

    // How a notice names the project, which with several loaded need not be the one on screen.
    private string DisplayName
        => ProjectFile is { } file ? Path.GetFileNameWithoutExtension(file)
            : Project.Value?.Name.Value ?? string.Empty;
}
