using System.Diagnostics.CodeAnalysis;
using Beutl.Configuration;
using Beutl.Editor.Services;
using Beutl.Editor.VersionControl;
using Beutl.Editor.VersionControl.Changes;
using Beutl.ProjectSystem;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.Editor.Components.VersionControlTab.ViewModels;

// The changes since the last version: a row pinned above the history while the working tree has changes, and the list
// of edits it opens. The list is computed only while the tab is in front, and again on each status notification.
internal partial class VersionControlTabViewModel
{
    private static readonly StringComparison s_scenePathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    private VersionChangeWorkingTreeSource _workingTreeSource = new();
    private CancellationTokenSource? _workingChangesCancellation;
    private int _workingChangesRevision;
    private bool _workingChangesStale;
    private string? _workingTreeHead;
    private IReadOnlyList<FileChange> _workingTreeChanges = [];
    private TimeDisplayFormat _timeDisplayFormat = TimeDisplayFormat.Timecode;

    public ReactivePropertySlim<bool> HasWorkingChanges { get; private set; }

    public VersionControlWorkingChangesRowViewModel WorkingChangesRow { get; private set; }

    public IReadOnlyList<VersionControlWorkingChangesRowViewModel> WorkingChangesRows { get; private set; }

    public ReactivePropertySlim<VersionControlWorkingChangesRowViewModel?> SelectedWorkingChangesRow
    {
        get;
        private set;
    }

    public ReadOnlyReactivePropertySlim<bool> IsWorkingChangesSelected { get; private set; }

    public VersionChangeListViewModel WorkingChanges { get; private set; }

    // The detail header's small line and title: a version's, or the working tree's.
    public ReadOnlyReactivePropertySlim<string?> DetailCaption { get; private set; }

    public ReadOnlyReactivePropertySlim<string?> DetailTitle { get; private set; }

    public ReactiveCommandSlim ShowWorkingChangesCommand { get; private set; }

    // Test seam: the latest computation of the changes since the last version, which tests await.
    internal Task WorkingChangesComputation { get; private set; } = Task.CompletedTask;

    // Test seam: reads the working tree's side of the changes.
    internal VersionChangeWorkingTreeSource WorkingTreeSource => _workingTreeSource;

    [MemberNotNull(
        nameof(HasWorkingChanges),
        nameof(WorkingChangesRow),
        nameof(WorkingChangesRows),
        nameof(SelectedWorkingChangesRow),
        nameof(IsWorkingChangesSelected),
        nameof(WorkingChanges),
        nameof(DetailCaption),
        nameof(DetailTitle),
        nameof(ShowWorkingChangesCommand)
    )]
    private void InitializeWorkingChanges()
    {
        HasWorkingChanges = new ReactivePropertySlim<bool>().DisposeWith(_disposables);
        WorkingChanges = new VersionChangeListViewModel(LocateChange, LoadChangeDiffAsync).DisposeWith(_disposables);
        WorkingChangesRow = new VersionControlWorkingChangesRowViewModel(WorkingChanges.Summary);
        WorkingChangesRows = [WorkingChangesRow];
        SelectedWorkingChangesRow = new ReactivePropertySlim<VersionControlWorkingChangesRowViewModel?>().DisposeWith(
            _disposables
        );
        IsWorkingChangesSelected = SelectedWorkingChangesRow
            .Select(static row => row is not null)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);
        DetailCaption = SelectedCommit
            .CombineLatest(IsWorkingChangesSelected, static (commit, working) =>
                working ? Strings.VersionChange_WorkingTree : commit?.Commit.ShortSha
            )
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);
        DetailTitle = SelectedCommit
            .CombineLatest(IsWorkingChangesSelected, static (commit, working) =>
                working ? Strings.VersionChange_SinceLastVersion : commit?.DisplayMessage
            )
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);
        ShowWorkingChangesCommand = new ReactiveCommandSlim()
            .WithSubscribe(OpenWorkingChangesDetail)
            .DisposeWith(_disposables);
        SelectedWorkingChangesRow
            .Where(static row => row is not null)
            .Subscribe(_ => OnWorkingChangesSelected())
            .DisposeWith(_disposables);
        IsSelected.Subscribe(OnVisibilityChanged).DisposeWith(_disposables);
        if (_editorContext.GetService(typeof(GlobalConfiguration)) is GlobalConfiguration configuration)
        {
            configuration
                .EditorConfig.TimeDisplayFormat.GetObservable()
                .Subscribe(format =>
                {
                    _timeDisplayFormat = format;
                    Reformat(WorkingChanges);
                    Reformat(CommitChanges);
                })
                .DisposeWith(_disposables);
        }

        void Reformat(VersionChangeListViewModel list)
        {
            if (list.Content is { } content)
            {
                list.Show(content, CreateRowFormatter(), reformat: true);
            }
        }
    }

    // The narrow layout and the status bar open the list over the history, as a version's changes open.
    internal void OpenWorkingChangesDetail()
    {
        if (!HasWorkingChanges.Value)
        {
            return;
        }

        SelectedWorkingChangesRow.Value = WorkingChangesRow;
        _showingDetail.Value = true;
    }

    internal void ShowWorkingChangesDetail()
    {
        if (IsWorkingChangesSelected.Value)
        {
            _showingDetail.Value = true;
        }
    }

    // A version and the changes since the last one are never selected together.
    private void OnWorkingChangesSelected()
    {
        if (SelectedCommit.Value is not null)
        {
            SelectedCommit.Value = null;
            SelectCommitChanges(null);
        }

        if (_workingChangesStale || WorkingChanges.Content is null)
        {
            RefreshWorkingChanges();
        }
    }

    private void OnVisibilityChanged(bool visible)
    {
        if (visible)
        {
            if (_workingChangesStale && !HasBlockingGuidance.Value)
            {
                RefreshWorkingChanges();
            }
        }
        else if (_workingChangesCancellation is not null)
        {
            // A computation for a tab behind another is left for when the tab comes back.
            CancelWorkingChanges();
            _workingChangesStale = true;
        }
    }

    // Called for every status the tab applies, so each notification refreshes the list or marks it out of date.
    private void UpdateWorkingChanges(WorkspaceStatus status)
    {
        _workingTreeHead = status.HeadCommit;
        _workingTreeChanges = status.Changes;
        if (status.IsClean)
        {
            HideWorkingChanges();
            return;
        }

        HasWorkingChanges.Value = true;
        _workingChangesStale = true;
        if (IsSelected.Value && !HasBlockingGuidance.Value)
        {
            RefreshWorkingChanges();
        }
    }

    private void HideWorkingChanges()
    {
        bool showingList = IsWorkingChangesSelected.Value && _showingDetail.Value;
        HasWorkingChanges.Value = false;
        _workingChangesStale = false;
        CancelWorkingChanges();
        SelectedWorkingChangesRow.Value = null;
        WorkingChanges.Clear();
        if (showingList)
        {
            _showingDetail.Value = false;
        }
    }

    private void ResetWorkingChanges()
    {
        HideWorkingChanges();
        _workingTreeHead = null;
        _workingTreeChanges = [];
        // The files read belong to the previous repository.
        _workingTreeSource = new VersionChangeWorkingTreeSource { ReadFile = _workingTreeSource.ReadFile };
    }

    private void RefreshWorkingChanges()
    {
        if (
            _disposed
            || !HasWorkingChanges.Value
            || _service is not { Repository: { } repository } service
            || _serviceBindingCancellation is null
        )
        {
            return;
        }

        _workingChangesStale = false;
        CancelWorkingChanges();
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_serviceBindingCancellation.Token);
        _workingChangesCancellation = cancellation;
        int revision = ++_workingChangesRevision;
        WorkingChanges.IsComputing.Value = true;
        WorkingChangesComputation = ComputeWorkingChangesAsync(service, repository, revision, cancellation);
    }

    private void CancelWorkingChanges()
    {
        _workingChangesRevision++;
        CancellationTokenSource? cancellation = _workingChangesCancellation;
        _workingChangesCancellation = null;
        try
        {
            cancellation?.Cancel();
        }
        catch (ObjectDisposedException) { }

        WorkingChanges.IsComputing.Value = false;
    }

    // A computation that a newer one superseded is canceled, and its result is dropped if it finishes anyway.
    private async Task ComputeWorkingChangesAsync(
        IProjectVersionControlService service,
        RepositoryInfo repository,
        int revision,
        CancellationTokenSource cancellation
    )
    {
        CancellationToken cancellationToken = cancellation.Token;
        IReadOnlyList<FileChange> statusChanges = _workingTreeChanges;
        string? head = _workingTreeHead;
        ProjectRevision fallbackRevision = head is null ? new ProjectRevision.Head() : new ProjectRevision.Commit(head);
        try
        {
            VersionChangeListContent content;
            try
            {
                content = service is IProjectRevisionReader reader
                    ? await _workingTreeSource.ComputeAsync(
                        reader,
                        repository.RepoRoot,
                        head,
                        CreateChangeContext(repository),
                        statusChanges,
                        cancellationToken
                    )
                    : VersionChangeWorkingTreeSource.ListFilesOnly(statusChanges, fallbackRevision);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to list the changes since the last version.");
                content = VersionChangeWorkingTreeSource.ListFilesOnly(statusChanges, fallbackRevision);
            }

            if (_disposed || revision != _workingChangesRevision || !ReferenceEquals(service, _service))
            {
                return;
            }

            WorkingChanges.Show(content, CreateRowFormatter());
            WorkingChanges.IsComputing.Value = false;
        }
        finally
        {
            if (ReferenceEquals(_workingChangesCancellation, cancellation))
            {
                _workingChangesCancellation = null;
            }

            cancellation.Dispose();
        }
    }

    private ProjectChangeContext CreateChangeContext(RepositoryInfo repository) =>
        new([
            .. GetProjectScenes(repository)
                .Select(static scene => new SceneDescriptor(
                    scene.Path,
                    string.IsNullOrWhiteSpace(scene.Scene.Name.Value)
                        ? Path.GetFileNameWithoutExtension(scene.Path)
                        : scene.Scene.Name.Value
                )),
        ]);

    private VersionChangeRowFormatter CreateRowFormatter()
    {
        var rates = new Dictionary<string, Rational>(StringComparer.Ordinal);
        if (_service?.Repository is { } repository)
        {
            foreach ((Scene scene, string path) in GetProjectScenes(repository))
            {
                rates.TryAdd(path, scene.GetFrameRate());
            }
        }

        Rational fallback = GetEditorScene().GetFrameRate();
        return new VersionChangeRowFormatter(_timeDisplayFormat, path =>
            rates.TryGetValue(path, out Rational rate) ? rate : fallback
        );
    }

    private Scene? GetEditorScene() =>
        _editorContext.GetService(typeof(Scene)) as Scene ?? _editorContext.Object as Scene;

    // The scenes of the open project, each with its file's path in the repository.
    private List<(Scene Scene, string Path)> GetProjectScenes(RepositoryInfo repository)
    {
        Scene? editorScene = GetEditorScene();
        IEnumerable<Scene> scenes =
            editorScene?.FindHierarchicalParent<Project>() is { } project ? project.Items.OfType<Scene>()
            : editorScene is null ? []
            : [editorScene];
        var result = new List<(Scene Scene, string Path)>();
        foreach (Scene scene in scenes)
        {
            if (scene.Uri is { IsFile: true } uri && ToRepositoryPath(repository, uri.LocalPath) is { } path)
            {
                result.Add((scene, path));
            }
        }

        return result;
    }

    private static string? ToRepositoryPath(RepositoryInfo repository, string fullPath)
    {
        string relative = Path.GetRelativePath(repository.RepoRoot, fullPath);
        if (
            Path.IsPathRooted(relative)
            || relative == ".."
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || relative.StartsWith("../", StringComparison.Ordinal)
        )
        {
            return null;
        }

        return relative.Replace('\\', '/');
    }

    private void LocateChange(VersionChangeTarget target, SceneLocateOptions options)
    {
        if (
            _disposed
            || _service?.Repository is not { } repository
            || _editorContext.GetService(typeof(ISceneLocator)) is not ISceneLocator locator
        )
        {
            return;
        }

        if (
            VersionChangeLocationResolver.Resolve(target, GetProjectScenes(repository), s_scenePathComparison) is
            { } location
        )
        {
            locator.Locate(location, options);
        }
    }

    // A list compared from a version's first parent shows the version's own line diff; any other, the diff from the
    // side it compared to the working tree.
    private Task<string> LoadChangeDiffAsync(
        ProjectRevision revision,
        string path,
        CancellationToken cancellationToken
    ) =>
        revision switch
        {
            ProjectRevision.ParentOf parent when _service is { } service => service.GetDiffAsync(
                parent.Sha,
                path,
                cancellationToken
            ),
            not ProjectRevision.ParentOf when _service is IProjectRevisionReader reader =>
                reader.GetDiffAgainstWorkingTreeAsync(revision, path, cancellationToken),
            _ => Task.FromResult(string.Empty),
        };
}
