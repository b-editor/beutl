using Beutl.Animation;
using Beutl.Configuration;
using Beutl.Editor.Components.VersionControlTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Editor.VersionControl;
using Beutl.Editor.VersionControl.Changes;
using Beutl.Extensibility;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Moq;
using Reactive.Bindings;
using static Beutl.UnitTests.Editor.VersionControl.Changes.ProjectChangeDetectorTesting;

namespace Beutl.UnitTests.Editor.VersionControl;

// The changes since the last version in the Version Control tab: the pinned row, the list, its refresh and the places
// its rows take the editor to. The old side comes from a mocked revision reader, the new side from files on disk.
[TestFixture]
public class VersionControlWorkingChangesTests
{
    private const string HeadSha = "0123456789abcdef0123456789abcdef01234567";
    private const string ScenePath = "scene/main.scene";
    private const string ClipPath = "scene/clip.belm";
    private const string GonePath = "scene/gone.belm";
    private const string ProjectPath = "project.bep";
    private static readonly Rational s_frameRate = new(30);

    private string _root = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), $"beutl-working-changes-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(_root, "scene"));
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Test]
    public async Task The_pinned_row_shows_only_while_the_working_tree_has_changes()
    {
        using Fixture fixture = await CreateFixtureAsync(dirty: false);
        VersionControlTabViewModel viewModel = fixture.ViewModel;
        Assert.That(viewModel.HasWorkingChanges.Value, Is.False);

        fixture.RaiseStatus(dirty: true);
        Assert.That(viewModel.HasWorkingChanges.Value, Is.True);
        viewModel.OpenWorkingChangesDetail();
        await viewModel.WorkingChangesComputation;
        Assert.That(viewModel.WorkingChanges.Rows, Is.Not.Empty);

        fixture.RaiseStatus(dirty: false);
        Assert.Multiple(() =>
        {
            Assert.That(viewModel.HasWorkingChanges.Value, Is.False);
            Assert.That(viewModel.IsWorkingChangesSelected.Value, Is.False);
            Assert.That(viewModel.ShowingDetail.Value, Is.False);
            Assert.That(viewModel.WorkingChanges.Rows, Is.Empty);
        });
    }

    [Test]
    public async Task Selecting_the_pinned_row_lists_the_changes_by_element()
    {
        using Fixture fixture = await CreateFixtureAsync();
        VersionControlTabViewModel viewModel = fixture.ViewModel;

        viewModel.SelectedWorkingChangesRow.Value = viewModel.WorkingChangesRow;
        await viewModel.WorkingChangesComputation;

        IReadOnlyList<VersionChangeRowViewModel> rows = viewModel.WorkingChanges.Rows;
        Assert.That(
            rows.OfType<VersionChangeSectionRowViewModel>().Select(row => row.Text),
            Is.EqualTo(
                new[]
                {
                    Format(Strings.VersionChange_ElementsFormat, 2),
                    Format(Strings.VersionChange_OtherFilesFormat, 1),
                }
            )
        );
        VersionChangeElementRowViewModel[] elements = [.. rows.OfType<VersionChangeElementRowViewModel>()];
        VersionChangeItemRowViewModel color = FindItem(viewModel, ProjectChangeKind.PropertyChanged);
        VersionChangeItemRowViewModel keyFrame = FindItem(viewModel, ProjectChangeKind.KeyFrameAdded);
        VersionChangeFileRowViewModel file = rows.OfType<VersionChangeFileRowViewModel>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(viewModel.DetailTitle.Value, Is.EqualTo(Strings.VersionChange_SinceLastVersion));
            Assert.That(viewModel.DetailCaption.Value, Is.EqualTo(Strings.VersionChange_WorkingTree));
            Assert.That(
                viewModel.WorkingChanges.Summary.Value,
                Is.EqualTo(
                    $"{Format(Strings.VersionChange_ElementsFormat, 2)} · {Format(Strings.VersionChange_FilesFormat, 1)}"
                )
            );
            Assert.That(viewModel.WorkingChangesRow.Summary.Value, Is.EqualTo(viewModel.WorkingChanges.Summary.Value));
            Assert.That(elements.Select(element => element.Name), Is.EqualTo(new[] { "Clip", "Gone" }));
            Assert.That(
                elements[0].Detail,
                Is.EqualTo(string.Format(Strings.VersionChange_ElementSpanFormat, 1, FormatTime(2), FormatTime(6)))
            );
            Assert.That(elements[0].IsExpanded.Value, Is.True);
            Assert.That(elements[0].Children, Is.EquivalentTo(new[] { color, keyFrame }));
            Assert.That(elements[1].IsRemoved, Is.True);
            Assert.That(elements[1].BadgeText, Is.EqualTo(Strings.VersionChange_Removed));
            Assert.That(elements[1].HasChildren, Is.False);
            Assert.That(color.OldText, Is.EqualTo("#FFFFFF"));
            Assert.That(color.NewText, Is.EqualTo("#FF0000"));
            Assert.That(color.HasOldSwatch && color.HasNewSwatch, Is.True);
            Assert.That(color.HasTime, Is.False);
            Assert.That(keyFrame.TimeText, Is.EqualTo(FormatTime(3)));
            Assert.That(file.Path, Is.EqualTo(ProjectPath));
            Assert.That(file.StatusText, Is.EqualTo("M"));
            Assert.That(file.IsText, Is.True);
            Assert.That(rows.OfType<VersionChangeNoteRowViewModel>(), Is.Empty);
        });

        elements[0].IsExpanded.Value = false;
        Assert.That(viewModel.WorkingChanges.Rows, Does.Not.Contain(color).And.Not.Contain(keyFrame));
        elements[0].IsExpanded.Value = true;
        Assert.That(
            viewModel.WorkingChanges.Rows.IndexOf(color),
            Is.GreaterThan(viewModel.WorkingChanges.Rows.IndexOf(elements[0]))
        );
    }

    [Test]
    public async Task The_status_bar_opens_the_pinned_row_and_a_version_replaces_it()
    {
        CommitInfo commit = new(HeadSha, HeadSha[..7], "Save", "Beutl Test", DateTimeOffset.UtcNow, SnapshotKind.Save);
        using Fixture fixture = await CreateFixtureAsync(history: [commit]);
        VersionControlTabViewModel viewModel = fixture.ViewModel;
        fixture
            .Service.Setup(x => x.GetCommitFilesAsync(HeadSha, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new FileChange(ClipPath, FileChangeStatus.Modified)]);
        await viewModel.SelectCommitAsync(viewModel.Commits[0]);

        viewModel.ShowWorkingChangesCommand.Execute();
        await viewModel.WorkingChangesComputation;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.SelectedWorkingChangesRow.Value, Is.SameAs(viewModel.WorkingChangesRow));
            Assert.That(viewModel.ShowingDetail.Value, Is.True);
            Assert.That(viewModel.SelectedCommit.Value, Is.Null);
        });

        // The wide history deselects its version when the pinned row takes over; the list stays open.
        await viewModel.SelectCommitAsync(null);
        Assert.That(viewModel.ShowingDetail.Value, Is.True);

        await viewModel.OpenCommitDetailAsync(viewModel.Commits[0]);
        Assert.Multiple(() =>
        {
            Assert.That(viewModel.SelectedWorkingChangesRow.Value, Is.Null);
            Assert.That(viewModel.SelectedCommit.Value, Is.SameAs(viewModel.Commits[0]));
            Assert.That(viewModel.DetailCaption.Value, Is.EqualTo(commit.ShortSha));
        });
    }

    // A save records a version, which reloads the history with no version selected; the open list stays open.
    [Test]
    public async Task A_new_version_in_the_history_keeps_the_open_list()
    {
        CommitInfo first = new(HeadSha, HeadSha[..7], "Save", "Beutl Test", DateTimeOffset.UtcNow, SnapshotKind.Save);
        using Fixture fixture = await CreateFixtureAsync(history: [first]);
        VersionControlTabViewModel viewModel = fixture.ViewModel;
        viewModel.OpenWorkingChangesDetail();
        await viewModel.WorkingChangesComputation;
        string next = new string('f', 40);
        CommitInfo second = new(next, next[..7], "Save", "Beutl Test", DateTimeOffset.UtcNow, SnapshotKind.Save);
        fixture
            .Service.Setup(x => x.GetHistoryAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([second, first]);

        fixture.Service.Raise(
            x => x.StatusChanged += null,
            fixture.Service.Object,
            new WorkspaceStatus("main", 0, 0, [new FileChange(ClipPath, FileChangeStatus.Modified)], false)
            {
                HeadCommit = next,
                NotificationSequence = 1,
                ChangeKind = RepositoryChangeKind.Metadata,
            }
        );
        await viewModel.Initialization;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.Commits.Select(commit => commit.Commit.Sha), Is.EqualTo(new[] { next, HeadSha }));
            Assert.That(viewModel.SelectedWorkingChangesRow.Value, Is.SameAs(viewModel.WorkingChangesRow));
            Assert.That(viewModel.ShowingDetail.Value, Is.True);
        });
    }

    [Test]
    public async Task A_worktree_notification_recomputes_only_while_the_tab_is_visible()
    {
        using Fixture fixture = await CreateFixtureAsync();
        VersionControlTabViewModel viewModel = fixture.ViewModel;

        fixture.RaiseStatus(dirty: true);
        await viewModel.WorkingChangesComputation;
        fixture.VerifyListed(Times.Never());

        viewModel.IsSelected.Value = true;
        await viewModel.WorkingChangesComputation;
        fixture.VerifyListed(Times.Once());
        Assert.That(viewModel.WorkingChangesRow.Summary.Value, Is.Not.Empty);

        fixture.RaiseStatus(dirty: true);
        await viewModel.WorkingChangesComputation;
        fixture.VerifyListed(Times.Exactly(2));

        viewModel.IsSelected.Value = false;
        fixture.RaiseStatus(dirty: true);
        await viewModel.WorkingChangesComputation;
        fixture.VerifyListed(Times.Exactly(2));
    }

    [Test]
    public async Task A_superseded_computation_is_discarded()
    {
        using Fixture fixture = await CreateFixtureAsync();
        VersionControlTabViewModel viewModel = fixture.ViewModel;
        viewModel.IsSelected.Value = true;
        await viewModel.WorkingChangesComputation;
        var stale = new TaskCompletionSource<IReadOnlyList<FileChange>>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        CancellationToken staleToken = default;
        int calls = 0;
        fixture
            .Reader.Setup(x =>
                x.GetChangesAgainstWorkingTreeAsync(It.IsAny<ProjectRevision>(), It.IsAny<CancellationToken>())
            )
            .Returns(
                (ProjectRevision _, CancellationToken token) =>
                {
                    if (++calls > 1)
                    {
                        return Task.FromResult<IReadOnlyList<FileChange>>([
                            new FileChange(ClipPath, FileChangeStatus.Modified),
                        ]);
                    }

                    staleToken = token;
                    return stale.Task;
                }
            );

        fixture.RaiseStatus(dirty: true);
        Task superseded = viewModel.WorkingChangesComputation;
        fixture.RaiseStatus(dirty: true);
        Task latest = viewModel.WorkingChangesComputation;
        Assert.That(staleToken.IsCancellationRequested, Is.True);
        stale.SetResult([new FileChange(ProjectPath, FileChangeStatus.Added)]);
        await superseded;
        await latest;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.WorkingChanges.Rows.OfType<VersionChangeFileRowViewModel>(), Is.Empty);
            Assert.That(
                viewModel.WorkingChanges.Rows.OfType<VersionChangeElementRowViewModel>().Single().Name,
                Is.EqualTo("Clip")
            );
            Assert.That(viewModel.WorkingChanges.IsComputing.Value, Is.False);
        });
    }

    [Test]
    public async Task A_read_limit_lists_the_files_only()
    {
        using Fixture fixture = await CreateFixtureAsync();
        VersionControlTabViewModel viewModel = fixture.ViewModel;
        fixture
            .Reader.Setup(x =>
                x.ReadFilesAsync(
                    It.IsAny<ProjectRevision>(),
                    It.IsAny<IReadOnlyCollection<string>>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .ThrowsAsync(new RevisionReadLimitExceededException(1024));

        viewModel.OpenWorkingChangesDetail();
        await viewModel.WorkingChangesComputation;

        IReadOnlyList<VersionChangeRowViewModel> rows = viewModel.WorkingChanges.Rows;
        Assert.Multiple(() =>
        {
            Assert.That(rows[0], Is.TypeOf<VersionChangeNoteRowViewModel>());
            Assert.That(((VersionChangeNoteRowViewModel)rows[0]).Text, Is.EqualTo(Strings.VersionChange_FileListOnly));
            Assert.That(rows.OfType<VersionChangeElementRowViewModel>(), Is.Empty);
            Assert.That(
                rows.OfType<VersionChangeFileRowViewModel>().Select(row => (row.Path, row.StatusText, row.IsText)),
                Is.EqualTo(new[] { (ProjectPath, "M", true), (ClipPath, "M", true), (GonePath, "D", true) })
            );
            Assert.That(
                viewModel.WorkingChanges.Summary.Value,
                Is.EqualTo(Format(Strings.VersionChange_FilesFormat, 3))
            );
        });
    }

    [Test]
    public async Task Clicking_an_element_row_selects_the_element_and_brings_nothing_else_to_the_front()
    {
        using Fixture fixture = await CreateListedFixtureAsync();
        VersionChangeElementRowViewModel clip = fixture
            .ViewModel.WorkingChanges.Rows.OfType<VersionChangeElementRowViewModel>()
            .First();

        fixture.ViewModel.WorkingChanges.Locate(clip);

        (SceneLocation location, SceneLocateOptions options) = fixture.Locator.Calls.Single();
        Assert.Multiple(() =>
        {
            Assert.That(options, Is.EqualTo(SceneLocateOptions.None));
            Assert.That(location.Scene, Is.SameAs(fixture.Scene));
            Assert.That(location.Element, Is.SameAs(fixture.Clip));
            Assert.That(location.TargetObject, Is.Null);
            Assert.That(location.Time, Is.Null);
            Assert.That(location.Range, Is.Null);
        });
    }

    [Test]
    public async Task Clicking_a_property_row_targets_the_object_that_holds_it()
    {
        using Fixture fixture = await CreateListedFixtureAsync();

        fixture.ViewModel.WorkingChanges.Locate(FindItem(fixture.ViewModel, ProjectChangeKind.PropertyChanged));

        (SceneLocation location, SceneLocateOptions options) = fixture.Locator.Calls.Single();
        Assert.Multiple(() =>
        {
            Assert.That(options, Is.EqualTo(SceneLocateOptions.None));
            Assert.That(location.Element, Is.SameAs(fixture.Clip));
            Assert.That(location.TargetObject, Is.SameAs(fixture.Brush));
            Assert.That(location.PropertyOwner, Is.SameAs(fixture.Brush));
            Assert.That(location.PropertyName, Is.EqualTo("Color"));
            Assert.That(location.KeyFrame, Is.Null);
            Assert.That(location.Time, Is.Null);
        });
    }

    [Test]
    public async Task Clicking_a_key_frame_row_targets_the_live_key_frame_and_its_time()
    {
        using Fixture fixture = await CreateListedFixtureAsync();
        // Moved after the list was computed: the click follows the key frame, not the time the list saw.
        fixture.AddedKeyFrame.KeyTime.Value = MediaTime.FromSeconds(1.5);

        fixture.ViewModel.WorkingChanges.Locate(FindItem(fixture.ViewModel, ProjectChangeKind.KeyFrameAdded));

        (SceneLocation location, SceneLocateOptions options) = fixture.Locator.Calls.Single();
        Assert.Multiple(() =>
        {
            Assert.That(options, Is.EqualTo(SceneLocateOptions.None));
            Assert.That(location.Element, Is.SameAs(fixture.Clip));
            Assert.That(location.TargetObject, Is.SameAs(fixture.Shape));
            Assert.That(location.PropertyName, Is.EqualTo("Width"));
            Assert.That(location.Animation, Is.SameAs(fixture.Animation));
            Assert.That(location.KeyFrame, Is.SameAs(fixture.AddedKeyFrame));
            // Without a time, the locator seeks to the key frame where it is now.
            Assert.That(location.Time, Is.Null);
        });
    }

    [Test]
    public async Task Clicking_a_removed_element_row_flashes_its_former_span()
    {
        using Fixture fixture = await CreateListedFixtureAsync();
        VersionChangeElementRowViewModel gone = fixture
            .ViewModel.WorkingChanges.Rows.OfType<VersionChangeElementRowViewModel>()
            .Single(row => row.IsRemoved);

        fixture.ViewModel.WorkingChanges.Locate(gone);

        (SceneLocation location, SceneLocateOptions options) = fixture.Locator.Calls.Single();
        Assert.Multiple(() =>
        {
            Assert.That(options, Is.EqualTo(SceneLocateOptions.None));
            Assert.That(location.Scene, Is.SameAs(fixture.Scene));
            Assert.That(location.Element, Is.Null);
            Assert.That(location.Range, Is.EqualTo(new TimeRange(MediaTime.FromSeconds(6), MediaTime.FromSeconds(2))));
            Assert.That(location.LayerNumber, Is.EqualTo(2));
            Assert.That(location.Time, Is.EqualTo(MediaTime.FromSeconds(6)));
        });
    }

    [Test]
    public async Task A_trimmed_end_seeks_to_the_last_frame_of_the_element()
    {
        using Fixture fixture = await CreateFixtureAsync(
            change: (element, _) => element.Length.Value = MediaTime.FromSeconds(3)
        );
        fixture.ViewModel.OpenWorkingChangesDetail();
        await fixture.ViewModel.WorkingChangesComputation;

        fixture.ViewModel.WorkingChanges.Locate(FindItem(fixture.ViewModel, ProjectChangeKind.Trimmed));

        Assert.That(fixture.Locator.Calls.Single().Location.Time, Is.EqualTo(MediaTime.FromFrames(149, s_frameRate)));
    }

    [Test]
    public async Task The_row_buttons_reveal_properties_or_open_the_graph_editor()
    {
        using Fixture fixture = await CreateListedFixtureAsync();
        VersionChangeItemRowViewModel color = FindItem(fixture.ViewModel, ProjectChangeKind.PropertyChanged);
        VersionChangeItemRowViewModel keyFrame = FindItem(fixture.ViewModel, ProjectChangeKind.KeyFrameAdded);

        fixture.ViewModel.WorkingChanges.RevealProperties(color);
        fixture.ViewModel.WorkingChanges.OpenGraphEditor(keyFrame);

        Assert.Multiple(() =>
        {
            Assert.That(color.CanRevealProperties, Is.True);
            Assert.That(color.CanOpenGraphEditor, Is.False);
            Assert.That(keyFrame.CanRevealProperties && keyFrame.CanOpenGraphEditor, Is.True);
            Assert.That(
                fixture.Locator.Calls.Select(call => call.Options),
                Is.EqualTo(new[] { SceneLocateOptions.RevealProperties, SceneLocateOptions.OpenGraphEditor })
            );
            Assert.That(fixture.Locator.Calls[1].Location.KeyFrame, Is.SameAs(fixture.AddedKeyFrame));
        });
    }

    [Test]
    public async Task An_unreadable_new_file_keeps_its_previous_result_until_the_next_notification()
    {
        using Fixture fixture = await CreateFixtureAsync();
        VersionControlTabViewModel viewModel = fixture.ViewModel;
        viewModel.IsSelected.Value = true;
        viewModel.OpenWorkingChangesDetail();
        await viewModel.WorkingChangesComputation;
        Assert.That(FindItem(viewModel, ProjectChangeKind.PropertyChanged).NewText, Is.EqualTo("#FF0000"));

        fixture.Brush.Color.Value = Colors.Blue;
        fixture.WriteClip(DateTime.UtcNow.AddMinutes(1));
        Func<string, byte[]> read = viewModel.WorkingTreeSource.ReadFile;
        viewModel.WorkingTreeSource.ReadFile = _ => throw new IOException("The file is in use.");
        fixture.RaiseStatus(dirty: true);
        await viewModel.WorkingChangesComputation;
        Assert.That(FindItem(viewModel, ProjectChangeKind.PropertyChanged).NewText, Is.EqualTo("#FF0000"));

        viewModel.WorkingTreeSource.ReadFile = read;
        fixture.RaiseStatus(dirty: true);
        await viewModel.WorkingChangesComputation;
        Assert.That(FindItem(viewModel, ProjectChangeKind.PropertyChanged).NewText, Is.EqualTo("#0000FF"));
    }

    [Test]
    public async Task Both_reads_use_the_HEAD_commit_the_status_named()
    {
        using Fixture fixture = await CreateListedFixtureAsync();
        var head = new ProjectRevision.Commit(HeadSha);

        fixture.Reader.Verify(
            x => x.GetChangesAgainstWorkingTreeAsync(head, It.IsAny<CancellationToken>()),
            Times.Once
        );
        fixture.Reader.Verify(
            x => x.ReadFilesAsync(head, It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()),
            Times.Once
        );
        fixture.Reader.Verify(
            x =>
                x.GetChangesAgainstWorkingTreeAsync(
                    It.Is<ProjectRevision>(revision => revision != head),
                    It.IsAny<CancellationToken>()
                ),
            Times.Never
        );
        fixture.Reader.Verify(
            x =>
                x.ReadFilesAsync(
                    It.Is<ProjectRevision>(revision => revision != head),
                    It.IsAny<IReadOnlyCollection<string>>(),
                    It.IsAny<CancellationToken>()
                ),
            Times.Never
        );
    }

    [Test]
    public async Task The_diff_toggle_reads_the_line_diff_of_a_text_file_at_the_same_commit()
    {
        using Fixture fixture = await CreateListedFixtureAsync();
        fixture
            .Reader.Setup(x =>
                x.GetDiffAgainstWorkingTreeAsync(
                    It.IsAny<ProjectRevision>(),
                    ProjectPath,
                    It.IsAny<CancellationToken>()
                )
            )
            .ReturnsAsync("@@ -1 +1 @@\n-old\n+new");
        VersionChangeFileRowViewModel file = fixture
            .ViewModel.WorkingChanges.Rows.OfType<VersionChangeFileRowViewModel>()
            .Single();

        file.IsDiffExpanded.Value = true;
        await file.DiffLoad;

        Assert.Multiple(() =>
        {
            Assert.That(file.DiffToggleText.Value, Is.EqualTo(Strings.VersionChange_HideDiff));
            Assert.That(
                file.DiffLines.Select(line => line.Kind),
                Is.EqualTo(
                    new[]
                    {
                        VersionControlDiffLineKind.Header,
                        VersionControlDiffLineKind.Removed,
                        VersionControlDiffLineKind.Added,
                    }
                )
            );
        });
        fixture.Reader.Verify(
            x =>
                x.GetDiffAgainstWorkingTreeAsync(
                    new ProjectRevision.Commit(HeadSha),
                    ProjectPath,
                    It.IsAny<CancellationToken>()
                ),
            Times.Once
        );
    }

    // Scene items are what the second part of the detector reports; the list and the locator handle them already.
    [Test]
    public void Scene_items_take_the_editor_to_live_markers_and_layers_and_to_a_removed_marker_time()
    {
        var scene = new Scene(1920, 1080, "Main") { FrameRate = { Value = s_frameRate } };
        var marker = new SceneMarker(MediaTime.FromSeconds(1));
        var layer = new TimelineLayer { ZIndex = { Value = 3 } };
        scene.Markers.Add(marker);
        scene.Layers.Add(layer);
        (Scene, string)[] scenes = [(scene, ScenePath)];

        SceneLocation? Resolve(ProjectChange change) =>
            VersionChangeLocationResolver.Resolve(
                new VersionChangeTarget(ScenePath, null, change),
                scenes,
                StringComparison.Ordinal
            );

        SceneLocation? liveMarker = Resolve(SceneItem(ProjectChangeKind.MarkerChanged, markerId: marker.Id.Value));
        SceneLocation? removedMarker = Resolve(
            SceneItem(ProjectChangeKind.MarkerRemoved, time: MediaTime.FromSeconds(4), markerId: Guid.NewGuid())
        );
        SceneLocation? liveLayer = Resolve(
            SceneItem(ProjectChangeKind.LayerSettingChanged, objectPath: [layer.Id.Value])
        );
        SceneLocation? setting = Resolve(SceneItem(ProjectChangeKind.SceneSettingChanged));

        Assert.Multiple(() =>
        {
            Assert.That(liveMarker?.Marker, Is.SameAs(marker));
            Assert.That(
                removedMarker?.Range,
                Is.EqualTo(new TimeRange(MediaTime.FromSeconds(4), MediaTime.FromFrames(1, s_frameRate)))
            );
            Assert.That(removedMarker?.LayerNumber, Is.Null);
            Assert.That(liveLayer?.Layer, Is.SameAs(layer));
            Assert.That(setting, Is.Null);
        });
    }

    [Test]
    public void Several_scenes_get_a_header_each_and_folded_changes_show_their_count()
    {
        var element = new ElementChanges(
            Guid.NewGuid(),
            ElementChangeStatus.Modified,
            "Title",
            "a/title.belm",
            0,
            MediaTime.Zero,
            MediaTime.FromSeconds(1),
            Colors.Red,
            [
                new ProjectChange(
                    ProjectChangeKind.KeyFrameValueChanged,
                    "Changed a keyframe value",
                    "Text › Size",
                    null,
                    null,
                    null,
                    [Guid.NewGuid()],
                    "Size",
                    KeyFrameId: Guid.NewGuid(),
                    Count: 5
                ),
            ]
        );
        var changes = new ProjectChangeSet(
            [
                new SceneChanges(
                    "a/a.scene",
                    "A",
                    [SceneItem(ProjectChangeKind.MarkerAdded, markerId: Guid.NewGuid(), count: 2)],
                    []
                ),
                new SceneChanges("b/b.scene", "B", [], [element]),
            ],
            []
        );
        var content = new VersionChangeListContent(changes, new ProjectRevision.Commit(HeadSha), OmittedFileCount: 3);
        var formatter = new VersionChangeRowFormatter(TimeDisplayFormat.Timecode, _ => s_frameRate);

        List<VersionChangeRowViewModel> rows = VersionChangeRowBuilder.Build(
            content,
            formatter,
            _ => true,
            _ => false,
            _ => { },
            _ => { }
        );

        Assert.Multiple(() =>
        {
            Assert.That(
                rows.OfType<VersionChangeSceneRowViewModel>().Select(row => row.Name),
                Is.EqualTo(new[] { "A", "B" })
            );
            Assert.That(
                rows.OfType<VersionChangeSectionRowViewModel>().Select(row => row.Text),
                Is.EqualTo(
                    new[] { Strings.VersionChange_SceneSection, Format(Strings.VersionChange_ElementsFormat, 1) }
                )
            );
            Assert.That(
                rows.OfType<VersionChangeElementRowViewModel>().Single().Children.Single().Title,
                Is.EqualTo("Changed a keyframe value ×5")
            );
            Assert.That(rows[^1], Is.TypeOf<VersionChangeNoteRowViewModel>());
            Assert.That(
                ((VersionChangeNoteRowViewModel)rows[^1]).Text,
                Is.EqualTo(Format(Strings.VersionChange_MoreFilesFormat, 3))
            );
            Assert.That(
                VersionChangeRowBuilder.Summarize(content),
                Is.EqualTo(
                    $"{Format(Strings.VersionChange_ElementsFormat, 1)} · {Format(Strings.VersionChange_MarkersFormat, 2)}"
                )
            );
        });
    }

    private static ProjectChange SceneItem(
        ProjectChangeKind kind,
        MediaTime? time = null,
        Guid? markerId = null,
        IReadOnlyList<Guid>? objectPath = null,
        int count = 1
    ) => new(kind, kind.ToString(), null, null, null, time, objectPath ?? [], null, MarkerId: markerId, Count: count);

    private static VersionChangeItemRowViewModel FindItem(
        VersionControlTabViewModel viewModel,
        ProjectChangeKind kind
    ) => viewModel.WorkingChanges.Rows.OfType<VersionChangeItemRowViewModel>().Single(row => row.Change.Kind == kind);

    private static string Format(string format, int count) =>
        string.Format(System.Globalization.CultureInfo.CurrentCulture, format, count);

    private static string FormatTime(double seconds) =>
        TimeDisplayFormatter.Format(MediaTime.FromSeconds(seconds), s_frameRate, TimeDisplayFormat.Timecode);

    private async Task<Fixture> CreateListedFixtureAsync()
    {
        Fixture fixture = await CreateFixtureAsync();
        fixture.ViewModel.OpenWorkingChangesDetail();
        await fixture.ViewModel.WorkingChangesComputation;
        return fixture;
    }

    // HEAD has "Clip" at 2 s for 4 s on layer 1, a white rectangle whose Width has a key frame at 0 s, and "Gone" at
    // 6 s for 2 s on layer 2. On disk the rectangle is red and has a second key frame at 1 s, "Gone" is deleted and the
    // project file changed.
    private async Task<Fixture> CreateFixtureAsync(
        bool dirty = true,
        IReadOnlyList<CommitInfo>? history = null,
        Action<Element, RectShape>? change = null
    )
    {
        var scene = new Scene(1920, 1080, "Main")
        {
            Uri = new Uri(Path.Combine(_root, "scene", "main.scene")),
            FrameRate = { Value = s_frameRate },
        };
        (Element clip, RectShape shape) = CreateElement();
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 10 } });
        shape.Width.SetKeyFrameAnimation(animation);
        scene.Children.Add(clip);
        var gone = new Element
        {
            Name = { Value = "Gone" },
            Start = { Value = MediaTime.FromSeconds(6) },
            Length = { Value = MediaTime.FromSeconds(2) },
            ZIndex = { Value = 2 },
        };
        gone.AddObject(new EllipseShape());
        var oldFiles = new Dictionary<string, byte[]?>(StringComparer.Ordinal)
        {
            [ClipPath] = ToBytes(clip),
            [GonePath] = ToBytes(gone),
            [ProjectPath] = [1, 2, 3],
        };
        var brush = (SolidColorBrush)shape.Fill.Value!;
        KeyFrame<float>? added = null;
        if (change is null)
        {
            brush.Color.Value = Colors.Red;
            added = new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = 20 } };
            animation.KeyFrames.Add(added);
        }
        else
        {
            change(clip, shape);
        }

        FileChange[] changes =
        [
            new(ProjectPath, FileChangeStatus.Modified),
            new(ClipPath, FileChangeStatus.Modified),
            new(GonePath, FileChangeStatus.Deleted),
        ];
        var service = new Mock<IProjectVersionControlService>();
        Mock<IProjectRevisionReader> reader = service.As<IProjectRevisionReader>();
        service.SetupGet(x => x.Repository).Returns(new RepositoryInfo(_root, _root));
        service
            .Setup(x => x.GetAvailabilityAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new GitAvailability(GitAvailabilityState.Installed, "git", new Version(2, 50, 0), LfsInstalled: false)
            );
        service
            .Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("main", 0, 0, dirty ? changes : [], false) { HeadCommit = HeadSha });
        service
            .Setup(x => x.GetHistoryAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(history ?? []);
        service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        reader
            .Setup(x => x.GetChangesAgainstWorkingTreeAsync(It.IsAny<ProjectRevision>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(changes);
        reader
            .Setup(x =>
                x.ReadFilesAsync(
                    It.IsAny<ProjectRevision>(),
                    It.IsAny<IReadOnlyCollection<string>>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .ReturnsAsync(
                (ProjectRevision _, IReadOnlyCollection<string> paths, CancellationToken _) =>
                    (IReadOnlyDictionary<string, byte[]?>)
                        paths.ToDictionary(
                            path => path,
                            path => oldFiles.GetValueOrDefault(path),
                            StringComparer.Ordinal
                        )
            );
        var locator = new RecordingSceneLocator();
        var context = new Mock<IEditorContext>();
        context
            .Setup(x => x.GetService(typeof(Beutl.Services.INotificationService)))
            .Returns(new Beutl.Services.NotificationService());
        context.Setup(x => x.GetService(typeof(ISceneLocator))).Returns(locator);
        context.Setup(x => x.GetService(typeof(Scene))).Returns(scene);
        var source = new ReactivePropertySlim<IProjectVersionControlService?>(service.Object);
        var viewModel = new VersionControlTabViewModel(
            Mock.Of<ToolTabExtension>(),
            context.Object,
            source,
            versionControlCoordinator: null,
            action => action()
        );
        var fixture = new Fixture(
            this,
            service,
            reader,
            locator,
            scene,
            clip,
            shape,
            brush,
            animation,
            added,
            viewModel,
            source
        );
        fixture.WriteClip(null);
        await File.WriteAllBytesAsync(Path.Combine(_root, ProjectPath), [4, 5, 6]);
        await viewModel.Initialization;
        return fixture;
    }

    private sealed class Fixture(
        VersionControlWorkingChangesTests owner,
        Mock<IProjectVersionControlService> service,
        Mock<IProjectRevisionReader> reader,
        RecordingSceneLocator locator,
        Scene scene,
        Element clip,
        RectShape shape,
        SolidColorBrush brush,
        KeyFrameAnimation<float> animation,
        KeyFrame<float>? addedKeyFrame,
        VersionControlTabViewModel viewModel,
        ReactivePropertySlim<IProjectVersionControlService?> source
    ) : IDisposable
    {
        private long _sequence;

        public Mock<IProjectVersionControlService> Service { get; } = service;

        public Mock<IProjectRevisionReader> Reader { get; } = reader;

        public RecordingSceneLocator Locator { get; } = locator;

        public Scene Scene { get; } = scene;

        public Element Clip { get; } = clip;

        public RectShape Shape { get; } = shape;

        public SolidColorBrush Brush { get; } = brush;

        public KeyFrameAnimation<float> Animation { get; } = animation;

        public KeyFrame<float>? AddedKeyFrame { get; } = addedKeyFrame;

        public VersionControlTabViewModel ViewModel { get; } = viewModel;

        public void WriteClip(DateTime? lastWriteTimeUtc)
        {
            string path = Path.Combine(owner._root, ClipPath);
            File.WriteAllBytes(path, ToBytes(Clip));
            if (lastWriteTimeUtc is { } time)
            {
                File.SetLastWriteTimeUtc(path, time);
            }
        }

        // A worktree notification, as the watcher raises after a save.
        public void RaiseStatus(bool dirty)
        {
            FileChange[] changes = dirty ? [new FileChange(ClipPath, FileChangeStatus.Modified)] : [];
            Service.Raise(
                x => x.StatusChanged += null,
                Service.Object,
                new WorkspaceStatus("main", 0, 0, changes, false)
                {
                    HeadCommit = HeadSha,
                    NotificationSequence = ++_sequence,
                    ChangeKind = RepositoryChangeKind.Worktree,
                }
            );
        }

        public void VerifyListed(Times times) =>
            Reader.Verify(
                x => x.GetChangesAgainstWorkingTreeAsync(It.IsAny<ProjectRevision>(), It.IsAny<CancellationToken>()),
                times
            );

        public void Dispose()
        {
            ViewModel.Dispose();
            source.Dispose();
        }
    }

    private sealed class RecordingSceneLocator : ISceneLocator
    {
        public List<(SceneLocation Location, SceneLocateOptions Options)> Calls { get; } = [];

        public void Locate(SceneLocation location, SceneLocateOptions options) => Calls.Add((location, options));
    }
}
