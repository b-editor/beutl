using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Components.VersionControlTab.ViewModels;
using Beutl.Editor.VersionControl;
using Beutl.Extensibility;
using Beutl.Language;
using Moq;
using Reactive.Bindings;

namespace Beutl.UnitTests.Editor.VersionControl;

[TestFixture]
public class VersionControlCombineModeTests
{
    private readonly Dictionary<string, Queue<TaskCompletionSource<CombineHistoryPreview>>> _previews = new(
        StringComparer.Ordinal
    );
    private Mock<IProjectVersionControlCoordinator> _coordinator = null!;
    private ReactivePropertySlim<IProjectVersionControlService?> _source = null!;
    private VersionControlTabViewModel _viewModel = null!;
    private CancellationToken _lastPreviewToken;

    [SetUp]
    public async Task SetUp()
    {
        _previews.Clear();
        CommitInfo[] commits = Enumerable.Range(1, 5).Reverse().Select(CreateCommit).ToArray();
        var service = new Mock<IProjectVersionControlService>();
        string root = Path.Combine(Path.GetTempPath(), "beutl-version-control-combine-mode");
        service.SetupGet(x => x.Repository).Returns(new RepositoryInfo(root, root));
        service
            .Setup(x => x.GetAvailabilityAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new GitAvailability(GitAvailabilityState.Installed, "git", new Version(2, 50, 0), LfsInstalled: false)
            );
        service
            .Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("main", 0, 0, [], false));
        service
            .Setup(x => x.GetHistoryAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(commits);
        service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _coordinator = new Mock<IProjectVersionControlCoordinator>();
        _coordinator
            .Setup(x =>
                x.PreviewCombineHistoryAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())
            )
            .Returns(
                (string sha, bool _, CancellationToken token) =>
                {
                    _lastPreviewToken = token;
                    return NextPreview(sha).Task;
                }
            );
        _source = new ReactivePropertySlim<IProjectVersionControlService?>(service.Object);
        _viewModel = new VersionControlTabViewModel(
            Mock.Of<ToolTabExtension>(),
            Mock.Of<IEditorContext>(context =>
                context.GetService(typeof(Beutl.Services.INotificationService))
                == new Beutl.Services.NotificationService()
            ),
            _source,
            _coordinator.Object,
            action => action()
        );
        await _viewModel.Initialization;
        Assert.That(_viewModel.Commits, Has.Count.EqualTo(5));
        Assert.That(_viewModel.CanCombineHistory.Value, Is.True);
    }

    [TearDown]
    public void TearDown()
    {
        _viewModel.Dispose();
        _source.Dispose();
    }

    [Test]
    public void The_menu_item_frames_the_picked_row_and_every_older_one()
    {
        _viewModel.HasMoreHistory.Value = true;
        VersionControlCommitViewModel picked = _viewModel.Commits[2];

        picked.CombineHistoryCommand.Execute();
        Complete(picked, Preview(128, 1_288_490_189, "v0.9", "beta-2"));

        Assert.Multiple(() =>
        {
            Assert.That(_viewModel.IsCombining.Value, Is.True);
            Assert.That(_viewModel.CombineBoundary.Value, Is.SameAs(picked));
            Assert.That(_viewModel.ShowLoadMore.Value, Is.False);
            Assert.That(
                _viewModel.Commits.Select(row => row.IsInCombineRange.Value),
                Is.EqualTo(new[] { false, false, true, true, true })
            );
            Assert.That(
                _viewModel.Commits.Select(row => row.CombineContentOpacity.Value),
                Is.EqualTo(new[] { 1, 1, 1, 0.4, 0.4 })
            );
            Assert.That(
                _viewModel.Commits.Select(row => row.IsCombineBoundary.Value),
                Is.EqualTo(new[] { false, false, true, false, false })
            );
            Assert.That(
                _viewModel.Commits.Select(row => row.IsCombineRangeEnd.Value),
                Is.EqualTo(new[] { false, false, false, false, true })
            );
            Assert.That(picked.ShowsCombineHeader.Value, Is.True);
            Assert.That(
                _viewModel.CombineHeaderText.Value,
                Is.EqualTo(string.Format(Strings.VersionControl_CombineHistoryHeaderFormat, 128))
            );
            Assert.That(
                _viewModel.CombineSummaryText.Value,
                Is.EqualTo(
                    string.Format(
                        Strings.VersionControl_CombineHistoryFreedFormat,
                        MediaFileInfo.FormatFileSize(1_288_490_189)
                    )
                )
            );
            Assert.That(
                _viewModel.CombineTagsText.Value,
                Is.EqualTo(string.Format(Strings.VersionControl_CombineHistoryRemovedTagsFormat, "v0.9, beta-2"))
            );
            Assert.That(_viewModel.IsCombinePreviewLoading.Value, Is.False);
            Assert.That(_viewModel.ConfirmCombineCommand.CanExecute(), Is.True);
        });
        _coordinator.Verify(
            x => x.PreviewCombineHistoryAsync(picked.Commit.Sha, true, It.IsAny<CancellationToken>()),
            Times.Once
        );
    }

    [Test]
    public void Moving_the_boundary_previews_again_and_only_the_latest_pick_wins()
    {
        VersionControlCommitViewModel first = _viewModel.Commits[1];
        VersionControlCommitViewModel second = _viewModel.Commits[3];
        VersionControlCommitViewModel third = _viewModel.Commits[4];
        first.CombineHistoryCommand.Execute();
        Complete(first, Preview(4, 0));

        _viewModel.MoveCombineBoundary(second);
        Assert.Multiple(() =>
        {
            // The previous numbers stay while the new preview runs.
            Assert.That(_viewModel.IsCombinePreviewLoading.Value, Is.True);
            Assert.That(
                _viewModel.CombineHeaderText.Value,
                Is.EqualTo(string.Format(Strings.VersionControl_CombineHistoryHeaderFormat, 4))
            );
            Assert.That(_viewModel.ConfirmCombineCommand.CanExecute(), Is.False);
            Assert.That(
                _viewModel.Commits.Select(row => row.IsInCombineRange.Value),
                Is.EqualTo(new[] { false, false, false, true, true })
            );
        });

        _viewModel.MoveCombineBoundary(third);
        Complete(third, Preview(1, 0, hasChanges: false));
        Complete(second, Preview(2, 0));

        Assert.Multiple(() =>
        {
            Assert.That(_viewModel.CombineBoundary.Value, Is.SameAs(third));
            Assert.That(_viewModel.IsCombinePreviewLoading.Value, Is.False);
            Assert.That(
                _viewModel.CombineSummaryText.Value,
                Is.EqualTo(Strings.VersionControl_CombineHistoryNothingToCombine)
            );
            Assert.That(_viewModel.CombineHeaderText.Value, Is.Empty);
            Assert.That(third.ShowsCombineHeader.Value, Is.False);
            // Nothing to combine: Combine stays disabled.
            Assert.That(_viewModel.ConfirmCombineCommand.CanExecute(), Is.False);
        });
        // Only the first preview fetches.
        _coordinator.Verify(
            x => x.PreviewCombineHistoryAsync(It.IsAny<string>(), true, It.IsAny<CancellationToken>()),
            Times.Once
        );
        _coordinator.Verify(
            x => x.PreviewCombineHistoryAsync(It.IsAny<string>(), false, It.IsAny<CancellationToken>()),
            Times.Exactly(2)
        );
    }

    [Test]
    public void The_menu_item_on_the_current_boundary_keeps_its_preview()
    {
        VersionControlCommitViewModel picked = _viewModel.Commits[2];
        picked.CombineHistoryCommand.Execute();
        Complete(picked, Preview(3, 2048));

        picked.CombineHistoryCommand.Execute();

        Assert.Multiple(() =>
        {
            Assert.That(
                _viewModel.CombineHeaderText.Value,
                Is.EqualTo(string.Format(Strings.VersionControl_CombineHistoryHeaderFormat, 3))
            );
            Assert.That(_viewModel.ConfirmCombineCommand.CanExecute(), Is.True);
        });
        _coordinator.Verify(
            x => x.PreviewCombineHistoryAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Once
        );
    }

    [Test]
    public void A_preview_the_coordinator_cancels_stops_calculating()
    {
        VersionControlCommitViewModel picked = _viewModel.Commits[2];
        picked.CombineHistoryCommand.Execute();

        _previews[picked.Commit.Sha].Dequeue().SetCanceled();

        Assert.Multiple(() =>
        {
            Assert.That(_viewModel.IsCombining.Value, Is.True);
            Assert.That(_viewModel.IsCombinePreviewLoading.Value, Is.False);
            Assert.That(_viewModel.ConfirmCombineCommand.CanExecute(), Is.False);
        });
    }

    [Test]
    public void Closing_the_tab_cancels_a_preview_still_fetching()
    {
        _viewModel.Commits[2].CombineHistoryCommand.Execute();
        CancellationToken token = _lastPreviewToken;

        _viewModel.Dispose();

        Assert.That(token.IsCancellationRequested, Is.True);
    }

    [Test]
    public void Cancel_leaves_the_mode()
    {
        VersionControlCommitViewModel picked = _viewModel.Commits[2];
        picked.CombineHistoryCommand.Execute();
        Complete(picked, Preview(3, 0));

        _viewModel.CancelCombineCommand.Execute();

        Assert.Multiple(() =>
        {
            Assert.That(_viewModel.IsCombining.Value, Is.False);
            Assert.That(_viewModel.CombineBoundary.Value, Is.Null);
            Assert.That(_viewModel.Commits.Any(row => row.IsInCombineRange.Value), Is.False);
            Assert.That(_viewModel.Commits.All(row => row.CombineContentOpacity.Value == 1), Is.True);
            Assert.That(_viewModel.CancelCombineCommand.CanExecute(), Is.False);
        });
    }

    [Test]
    public void Another_version_control_operation_leaves_the_mode()
    {
        VersionControlCommitViewModel picked = _viewModel.Commits[2];
        picked.CombineHistoryCommand.Execute();

        _viewModel.IsRemoteOperationRunning.Value = true;

        Assert.That(_viewModel.IsCombining.Value, Is.False);
    }

    [Test]
    public async Task Combine_runs_the_cycle_once_and_leaves_the_mode()
    {
        VersionControlCommitViewModel picked = _viewModel.Commits[2];
        var cycle = new TaskCompletionSource<RemoteOpResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _coordinator
            .Setup(x =>
                x.CombineHistoryAsync(picked.Commit.Sha, It.IsAny<IProgress<string>?>(), It.IsAny<CancellationToken>())
            )
            .Returns(cycle.Task);
        picked.CombineHistoryCommand.Execute();
        Complete(picked, Preview(3, 2048));

        Task combine = _viewModel.ConfirmCombineCommand.ExecuteAsync();
        Assert.Multiple(() =>
        {
            // The combine's own remote operation keeps the mode, with the buttons disabled.
            Assert.That(_viewModel.IsCombining.Value, Is.True);
            Assert.That(_viewModel.IsCombineRunning.Value, Is.True);
            Assert.That(_viewModel.ConfirmCombineCommand.CanExecute(), Is.False);
            // Neither Cancel nor Esc can leave a combine that runs.
            Assert.That(_viewModel.CancelCombineCommand.CanExecute(), Is.False);
        });
        cycle.SetResult(new RemoteOpResult.Success());
        await combine;

        Assert.Multiple(() =>
        {
            Assert.That(_viewModel.IsCombining.Value, Is.False);
            Assert.That(_viewModel.IsCombineRunning.Value, Is.False);
        });
        _coordinator.Verify(
            x =>
                x.CombineHistoryAsync(picked.Commit.Sha, It.IsAny<IProgress<string>?>(), It.IsAny<CancellationToken>()),
            Times.Once
        );
    }

    private TaskCompletionSource<CombineHistoryPreview> NextPreview(string sha)
    {
        if (!_previews.TryGetValue(sha, out Queue<TaskCompletionSource<CombineHistoryPreview>>? queue))
        {
            _previews[sha] = queue = new Queue<TaskCompletionSource<CombineHistoryPreview>>();
        }

        var completion = new TaskCompletionSource<CombineHistoryPreview>();
        queue.Enqueue(completion);
        return completion;
    }

    private void Complete(VersionControlCommitViewModel row, CombineHistoryPreview preview) =>
        _previews[row.Commit.Sha].Dequeue().SetResult(preview);

    private static CombineHistoryPreview Preview(int count, long freed, params string[] tags) =>
        Preview(count, freed, hasChanges: true, tags);

    private static CombineHistoryPreview Preview(int count, long freed, bool hasChanges, params string[] tags) =>
        new(new string('a', 40), DateTimeOffset.UnixEpoch, count, freed, tags, hasChanges, ResumesPendingPush: false);

    private static CommitInfo CreateCommit(int index)
    {
        string sha = index.ToString("x40", System.Globalization.CultureInfo.InvariantCulture);
        return new CommitInfo(
            sha,
            sha[..7],
            $"commit {index}",
            "Beutl Test",
            new DateTimeOffset(2026, 1, index, 0, 0, 0, TimeSpan.Zero),
            SnapshotKind.Save
        );
    }
}
