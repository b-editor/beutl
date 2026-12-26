using System.Text;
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

// A selected version's changes in the Version Control tab, over a real repository: the changes the version recorded,
// and its difference from the working tree.
[TestFixture]
[Parallelizable(ParallelScope.Self)]
public sealed class VersionControlCommitChangesTests : RealGitTestRepository
{
    private const string ClipPath = "scene/clip.belm";
    private const string OtherPath = "scene/other.belm";
    private const string NotesPath = "README.md";

    [Test]
    public async Task Changes_in_this_version_list_its_own_edits_and_nothing_from_the_version_before()
    {
        TwoVersions versions = await CommitTwoVersionsAsync();
        await using Fixture fixture = await CreateFixtureAsync(versions.Clip, versions.Other);
        VersionControlTabViewModel viewModel = fixture.ViewModel;

        await fixture.SelectAsync(versions.Second);

        VersionChangeElementRowViewModel clip = viewModel
            .CommitChanges.Rows.OfType<VersionChangeElementRowViewModel>()
            .Single();
        VersionChangeItemRowViewModel color = FindItem(viewModel, ProjectChangeKind.PropertyChanged);
        VersionChangeFileRowViewModel notes = viewModel
            .CommitChanges.Rows.OfType<VersionChangeFileRowViewModel>()
            .Single();
        Assert.Multiple(() =>
        {
            Assert.That(viewModel.CommitChangesMode.Value, Is.EqualTo(VersionCommitChangesMode.InThisVersion));
            Assert.That(
                viewModel.CommitChanges.Content?.Revision,
                Is.EqualTo(new ProjectRevision.ParentOf(versions.Second))
            );
            Assert.That(clip.Name, Is.EqualTo("Clip"));
            Assert.That(clip.Element.Status, Is.EqualTo(ElementChangeStatus.Modified));
            Assert.That(clip.Children, Is.EqualTo(new[] { color }));
            Assert.That(color.OldText, Is.EqualTo("#FFFFFF"));
            Assert.That(color.NewText, Is.EqualTo("#FF0000"));
            Assert.That(notes.Path, Is.EqualTo(NotesPath));
            Assert.That(notes.StatusText, Is.EqualTo("M"));
            Assert.That(
                viewModel.CommitChanges.Summary.Value,
                Is.EqualTo(
                    $"{Format(Strings.VersionChange_ElementsFormat, 1)} · {Format(Strings.VersionChange_FilesFormat, 1)}"
                )
            );
            Assert.That(viewModel.IsHeadCommitNoteVisible.Value, Is.False);
        });

        // An other file's line diff is the version's own.
        Assert.That(notes.IsText, Is.True);
        notes.IsDiffExpanded.Value = true;
        await notes.DiffLoad;
        Assert.That(
            notes.DiffLines.Select(line => line.Text),
            Does.Contain("-first notes").And.Contain("+second notes")
        );
    }

    [Test]
    public async Task The_root_version_lists_everything_it_holds_as_added()
    {
        TwoVersions versions = await CommitTwoVersionsAsync();
        await using Fixture fixture = await CreateFixtureAsync(versions.Clip, versions.Other);
        VersionControlTabViewModel viewModel = fixture.ViewModel;

        await fixture.SelectAsync(versions.First);

        VersionChangeElementRowViewModel[] elements =
        [
            .. viewModel.CommitChanges.Rows.OfType<VersionChangeElementRowViewModel>(),
        ];
        Assert.Multiple(() =>
        {
            Assert.That(elements.Select(element => element.Name), Is.EqualTo(new[] { "Clip", "Other" }));
            Assert.That(elements.All(element => element.IsAdded), Is.True);
            Assert.That(elements.All(element => element.BadgeText == Strings.VersionChange_Added), Is.True);
            Assert.That(
                viewModel
                    .CommitChanges.Rows.OfType<VersionChangeFileRowViewModel>()
                    .Select(file => (file.Path, file.StatusText)),
                Is.EqualTo(new[] { (NotesPath, "A") })
            );
        });
    }

    [Test]
    public async Task Difference_from_now_lists_what_changed_since_the_version_and_follows_the_working_tree()
    {
        TwoVersions versions = await CommitTwoVersionsAsync();
        versions.Clip.Start.Value = MediaTime.FromSeconds(3);
        Write(ClipPath, ToBytes(versions.Clip));
        Write(NotesPath, Encoding.UTF8.GetBytes("third notes\n"));
        await using Fixture fixture = await CreateFixtureAsync(versions.Clip, versions.Other);
        VersionControlTabViewModel viewModel = fixture.ViewModel;
        viewModel.IsSelected.Value = true;
        viewModel.CommitChangesMode.Value = VersionCommitChangesMode.FromNow;

        // From the first version: the second version's color and the move on disk.
        await fixture.SelectAsync(versions.First);
        VersionChangeFileRowViewModel notes = viewModel
            .CommitChanges.Rows.OfType<VersionChangeFileRowViewModel>()
            .Single();
        Assert.That(notes.IsText, Is.True);
        notes.IsDiffExpanded.Value = true;
        await notes.DiffLoad;
        Assert.Multiple(() =>
        {
            Assert.That(
                viewModel.CommitChanges.Content?.Revision,
                Is.EqualTo(new ProjectRevision.Commit(versions.First))
            );
            Assert.That(
                ItemKinds(viewModel),
                Is.EquivalentTo(new[] { ProjectChangeKind.PropertyChanged, ProjectChangeKind.Moved })
            );
            Assert.That(viewModel.IsHeadCommitNoteVisible.Value, Is.False);
            Assert.That(
                notes.DiffLines.Select(line => line.Text),
                Does.Contain("-first notes").And.Contain("+third notes")
            );
        });

        // From the checked-out version, the same as the changes since the last version, which the note says.
        await fixture.SelectAsync(versions.Second);
        Assert.Multiple(() =>
        {
            Assert.That(
                viewModel.CommitChanges.Content?.Revision,
                Is.EqualTo(new ProjectRevision.Commit(versions.Second))
            );
            Assert.That(ItemKinds(viewModel), Is.EqualTo(new[] { ProjectChangeKind.Moved }));
            Assert.That(viewModel.IsHeadCommitNoteVisible.Value, Is.True);
        });

        // A save while the tab is in front lists the newer change.
        versions.Clip.Length.Value = MediaTime.FromSeconds(2);
        Write(ClipPath, ToBytes(versions.Clip), DateTime.UtcNow.AddMinutes(1));
        await fixture.Service.RaiseWorktreeStatusAsync();
        await viewModel.CommitChangesComputation;
        Assert.That(
            ItemKinds(viewModel),
            Is.EquivalentTo(new[] { ProjectChangeKind.Moved, ProjectChangeKind.Trimmed })
        );

        // Behind another tab it waits for the tab to come back.
        viewModel.IsSelected.Value = false;
        Task shown = viewModel.CommitChangesComputation;
        versions.Clip.Start.Value = MediaTime.FromSeconds(2);
        Write(ClipPath, ToBytes(versions.Clip), DateTime.UtcNow.AddMinutes(2));
        await fixture.Service.RaiseWorktreeStatusAsync();
        Assert.Multiple(() =>
        {
            Assert.That(viewModel.CommitChangesComputation, Is.SameAs(shown));
            Assert.That(
                ItemKinds(viewModel),
                Is.EquivalentTo(new[] { ProjectChangeKind.Moved, ProjectChangeKind.Trimmed })
            );
        });

        viewModel.IsSelected.Value = true;
        await viewModel.CommitChangesComputation;
        Assert.That(ItemKinds(viewModel), Is.EqualTo(new[] { ProjectChangeKind.Trimmed }));
    }

    [Test]
    public async Task The_pinned_list_expands_untracked_text_and_keeps_binary_files_closed()
    {
        TwoVersions versions = await CommitTwoVersionsAsync();
        Write("captions.srt", "1\n00:00:00,000 --> 00:00:01,000\nHello\n"u8.ToArray());
        Write("image.png", [137, 80, 78, 71, 0, 1]);
        Write(".gitattributes", "*.mp4 filter=lfs diff=lfs merge=lfs -text\n"u8.ToArray());
        // The LFS attribute, not the sample bytes, makes this row binary.
        Write("clip.mp4", "looks like ordinary text\n"u8.ToArray());
        await using Fixture fixture = await CreateFixtureAsync(versions.Clip, versions.Other);
        VersionControlTabViewModel viewModel = fixture.ViewModel;
        viewModel.IsSelected.Value = true;
        await fixture.Service.RaiseWorktreeStatusAsync();
        viewModel.OpenWorkingChangesDetail();
        await viewModel.WorkingChangesComputation;

        VersionChangeFileRowViewModel[] rows =
        [
            .. viewModel.WorkingChanges.Rows.OfType<VersionChangeFileRowViewModel>(),
        ];
        VersionChangeFileRowViewModel captions = rows.Single(row => row.Path == "captions.srt");
        Assert.Multiple(() =>
        {
            Assert.That(captions.IsText, Is.True);
            Assert.That(rows.Single(row => row.Path == "image.png").IsText, Is.False);
            Assert.That(rows.Single(row => row.Path == "clip.mp4").IsText, Is.False);
        });
        captions.IsDiffExpanded.Value = true;
        await captions.DiffLoad;
        Assert.That(captions.DiffLines.Select(line => line.Text), Does.Contain("+Hello"));

        // A file can change type without changing its path or Added status.
        Write("captions.srt", [0, 0, 1], DateTime.UtcNow.AddMinutes(1));
        await fixture.Service.RaiseWorktreeStatusAsync();
        await viewModel.WorkingChangesComputation;
        Assert.Multiple(() =>
        {
            Assert.That(captions.IsText, Is.False);
            Assert.That(captions.IsDiffExpanded.Value, Is.False);
            Assert.That(captions.DiffLines, Is.Empty);
        });
    }

    [Test]
    public async Task A_historical_lfs_pointer_stays_binary_after_its_attribute_is_removed()
    {
        TwoVersions versions = await CommitTwoVersionsAsync();
        const string MediaPath = "asset-with-custom-extension.example";
        const string ImagePath = "image.png";
        await CommitAsync(
            "add LFS pointer and binary image",
            (".gitattributes", "*.example filter=lfs diff=lfs merge=lfs -text\n"u8.ToArray()),
            (
                MediaPath,
                Encoding.UTF8.GetBytes(
                    $"version https://git-lfs.github.com/spec/v1\noid sha256:{new string('a', 64)}\nsize 104857600\n"
                )
            ),
            (ImagePath, new byte[] { 137, 80, 78, 71, 0, 1 })
        );
        string mediaVersion = await GetHeadCommitAsync();
        await RunGitAsync("rm", "--", ".gitattributes");
        await RunGitAsync("commit", "-m", "remove the attribute");
        await using Fixture fixture = await CreateFixtureAsync(versions.Clip, versions.Other);

        await fixture.SelectAsync(mediaVersion);

        VersionChangeFileRowViewModel[] rows =
        [
            .. fixture.ViewModel.CommitChanges.Rows.OfType<VersionChangeFileRowViewModel>(),
        ];
        Assert.Multiple(() =>
        {
            Assert.That(rows.Single(row => row.Path == MediaPath).IsText, Is.False);
            Assert.That(rows.Single(row => row.Path == ImagePath).IsText, Is.False);
            Assert.That(rows.Single(row => row.Path == ".gitattributes").IsText, Is.True);
        });
    }

    [Test]
    public async Task The_mode_stays_for_another_version_and_a_version_is_read_once()
    {
        TwoVersions versions = await CommitTwoVersionsAsync();
        await using Fixture fixture = await CreateFixtureAsync(versions.Clip, versions.Other);
        VersionControlTabViewModel viewModel = fixture.ViewModel;

        await fixture.SelectAsync(versions.Second);
        await fixture.SelectAsync(versions.First);
        await fixture.SelectAsync(versions.Second);
        Assert.Multiple(() =>
        {
            Assert.That(fixture.Service.ChangesBetweenCalls, Is.EqualTo(2));
            Assert.That(
                viewModel.CommitChanges.Rows.OfType<VersionChangeElementRowViewModel>().Single().Name,
                Is.EqualTo("Clip")
            );
        });

        viewModel.CommitChangesMode.Value = VersionCommitChangesMode.FromNow;
        await viewModel.CommitChangesComputation;
        Assert.That(viewModel.CommitChanges.Content?.Revision, Is.EqualTo(new ProjectRevision.Commit(versions.Second)));

        await fixture.SelectAsync(versions.First);
        Assert.Multiple(() =>
        {
            Assert.That(viewModel.CommitChangesMode.Value, Is.EqualTo(VersionCommitChangesMode.FromNow));
            Assert.That(
                viewModel.CommitChanges.Content?.Revision,
                Is.EqualTo(new ProjectRevision.Commit(versions.First))
            );
            Assert.That(ItemKinds(viewModel), Is.EqualTo(new[] { ProjectChangeKind.PropertyChanged }));
        });
    }

    [Test]
    public async Task A_superseded_computation_is_discarded()
    {
        TwoVersions versions = await CommitTwoVersionsAsync();
        await using Fixture fixture = await CreateFixtureAsync(versions.Clip, versions.Other);
        VersionControlTabViewModel viewModel = fixture.ViewModel;
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken heldToken = default;
        fixture.Service.HoldNextChangesBetween = token =>
        {
            heldToken = token;
            return held.Task;
        };

        await viewModel.SelectCommitAsync(fixture.Find(versions.First));
        Task superseded = viewModel.CommitChangesComputation;
        await viewModel.SelectCommitAsync(fixture.Find(versions.Second));
        Task latest = viewModel.CommitChangesComputation;
        Assert.That(heldToken.IsCancellationRequested, Is.True);
        held.SetResult();
        await superseded;
        await latest;

        Assert.Multiple(() =>
        {
            Assert.That(
                viewModel.CommitChanges.Content?.Revision,
                Is.EqualTo(new ProjectRevision.ParentOf(versions.Second))
            );
            Assert.That(
                viewModel.CommitChanges.Rows.OfType<VersionChangeElementRowViewModel>().Select(element => element.Name),
                Is.EqualTo(new[] { "Clip" })
            );
            Assert.That(viewModel.CommitChanges.IsComputing.Value, Is.False);
        });
    }

    [Test]
    public async Task An_element_missing_from_the_live_scene_is_located_by_its_span_and_layer()
    {
        TwoVersions versions = await CommitTwoVersionsAsync(changeOther: true);
        File.Delete(Path.Combine(Root, OtherPath));
        await using Fixture fixture = await CreateFixtureAsync(versions.Clip);
        VersionControlTabViewModel viewModel = fixture.ViewModel;
        await fixture.SelectAsync(versions.Second);
        VersionChangeElementRowViewModel other = viewModel
            .CommitChanges.Rows.OfType<VersionChangeElementRowViewModel>()
            .Single(element => element.Name == "Other");

        viewModel.CommitChanges.Locate(other.Children.Single());
        viewModel.CommitChanges.Locate(
            viewModel
                .CommitChanges.Rows.OfType<VersionChangeElementRowViewModel>()
                .Single(element => element.Name == "Clip")
        );

        (SceneLocation missing, SceneLocateOptions missingOptions) = fixture.Locator.Calls[0];
        (SceneLocation live, _) = fixture.Locator.Calls[1];
        Assert.Multiple(() =>
        {
            Assert.That(missingOptions, Is.EqualTo(SceneLocateOptions.None));
            Assert.That(missing.Scene, Is.SameAs(fixture.Scene));
            Assert.That(missing.Element, Is.Null);
            Assert.That(missing.Range, Is.EqualTo(new TimeRange(MediaTime.FromSeconds(6), MediaTime.FromSeconds(2))));
            Assert.That(missing.LayerNumber, Is.EqualTo(2));
            Assert.That(missing.Time, Is.EqualTo(MediaTime.FromSeconds(6)));
            Assert.That(live.Element, Is.SameAs(versions.Clip));
            Assert.That(live.Range, Is.Null);
        });
    }

    private static VersionChangeItemRowViewModel FindItem(
        VersionControlTabViewModel viewModel,
        ProjectChangeKind kind
    ) => viewModel.CommitChanges.Rows.OfType<VersionChangeItemRowViewModel>().Single(row => row.Change.Kind == kind);

    private static ProjectChangeKind[] ItemKinds(VersionControlTabViewModel viewModel) =>
        [.. viewModel.CommitChanges.Rows.OfType<VersionChangeItemRowViewModel>().Select(row => row.Change.Kind)];

    private static string Format(string format, int count) =>
        string.Format(System.Globalization.CultureInfo.CurrentCulture, format, count);

    // The first version holds "Clip", a white rectangle at 2 s for 4 s on layer 1, "Other", a white rectangle at 6 s
    // for 2 s on layer 2, and notes. The second makes Clip red and rewrites the notes, and with changeOther makes Other
    // blue. The working tree is left as the second version.
    private async Task<TwoVersions> CommitTwoVersionsAsync(bool changeOther = false)
    {
        (Element clip, RectShape clipShape) = CreateElement();
        var other = new Element
        {
            Name = { Value = "Other" },
            Start = { Value = MediaTime.FromSeconds(6) },
            Length = { Value = MediaTime.FromSeconds(2) },
            ZIndex = { Value = 2 },
        };
        var otherShape = new RectShape { Fill = { Value = new SolidColorBrush(Colors.White) } };
        other.AddObject(otherShape);
        await CommitAsync(
            "first",
            (ClipPath, ToBytes(clip)),
            (OtherPath, ToBytes(other)),
            (NotesPath, Encoding.UTF8.GetBytes("first notes\n"))
        );
        string first = await GetHeadCommitAsync();

        ((SolidColorBrush)clipShape.Fill.Value!).Color.Value = Colors.Red;
        List<(string, byte[])> files =
        [
            (ClipPath, ToBytes(clip)),
            (NotesPath, Encoding.UTF8.GetBytes("second notes\n")),
        ];
        if (changeOther)
        {
            ((SolidColorBrush)otherShape.Fill.Value!).Color.Value = Colors.Blue;
            files.Add((OtherPath, ToBytes(other)));
        }

        await CommitAsync("second", [.. files]);
        return new TwoVersions(clip, other, first, await GetHeadCommitAsync());
    }

    private async Task CommitAsync(string message, params (string Path, byte[] Bytes)[] files)
    {
        foreach ((string path, byte[] bytes) in files)
        {
            Write(path, bytes);
        }

        await RunGitAsync(["add", "--", .. files.Select(static file => file.Path)]);
        await RunGitAsync("commit", "-m", message);
    }

    private void Write(string path, byte[] bytes, DateTime? lastWriteTimeUtc = null)
    {
        string fullPath = Path.Combine(Root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllBytes(fullPath, bytes);
        if (lastWriteTimeUtc is { } time)
        {
            File.SetLastWriteTimeUtc(fullPath, time);
        }
    }

    private async Task<string> GetHeadCommitAsync() => (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();

    // The scene's file sits beside the element files, so their changes group under it.
    private async Task<Fixture> CreateFixtureAsync(params Element[] liveElements)
    {
        var scene = new Scene(1920, 1080, "Main")
        {
            Uri = new Uri(Path.Combine(Root, "scene", "main.scene")),
            FrameRate = { Value = new Rational(30) },
        };
        foreach (Element element in liveElements)
        {
            scene.Children.Add(element);
        }

        var service = new NotifyingGitService(
            new GitCliVersionControlService(CreateInstalledLocator(), Repository, watcher: null, _ => CreateRunner())
        );
        var locator = new RecordingSceneLocator();
        var context = new Mock<IEditorContext>();
        context
            .Setup(x => x.GetService(typeof(Beutl.Services.INotificationService)))
            .Returns(new Beutl.Services.NotificationService());
        context.Setup(x => x.GetService(typeof(ISceneLocator))).Returns(locator);
        context.Setup(x => x.GetService(typeof(Scene))).Returns(scene);
        var source = new ReactivePropertySlim<IProjectVersionControlService?>(service);
        var viewModel = new VersionControlTabViewModel(
            Mock.Of<ToolTabExtension>(),
            context.Object,
            source,
            versionControlCoordinator: null,
            action => action()
        );
        await viewModel.Initialization;
        return new Fixture(service, source, viewModel, locator, scene);
    }

    private sealed record TwoVersions(Element Clip, Element Other, string First, string Second);

    private sealed class Fixture(
        NotifyingGitService service,
        ReactivePropertySlim<IProjectVersionControlService?> source,
        VersionControlTabViewModel viewModel,
        RecordingSceneLocator locator,
        Scene scene
    ) : IAsyncDisposable
    {
        public NotifyingGitService Service { get; } = service;

        public VersionControlTabViewModel ViewModel { get; } = viewModel;

        public RecordingSceneLocator Locator { get; } = locator;

        public Scene Scene { get; } = scene;

        public VersionControlCommitViewModel Find(string sha) =>
            ViewModel.Commits.Single(commit => commit.Commit.Sha == sha);

        public async Task SelectAsync(string sha)
        {
            await ViewModel.SelectCommitAsync(Find(sha));
            await ViewModel.CommitChangesComputation;
        }

        // A canceled computation may still be running Git in the repository, which the test deletes afterwards.
        public async ValueTask DisposeAsync()
        {
            ViewModel.Dispose();
            await Task.WhenAll(ViewModel.WorkingChangesComputation, ViewModel.CommitChangesComputation);
            source.Dispose();
            Service.Dispose();
        }
    }

    // The real service, with status notifications the test raises and a listing of a version's changes it can hold.
    private sealed class NotifyingGitService(GitCliVersionControlService inner)
        : IProjectVersionControlService,
            IProjectRevisionReader,
            IDisposable
    {
        private long _sequence;

        public event EventHandler<WorkspaceStatus>? StatusChanged;

        public Func<CancellationToken, Task>? HoldNextChangesBetween { get; set; }

        public int ChangesBetweenCalls { get; private set; }

        public RepositoryInfo? Repository => inner.Repository;

        // A worktree notification, as the watcher raises after a save.
        public async Task RaiseWorktreeStatusAsync()
        {
            WorkspaceStatus status = await inner.GetStatusAsync(CancellationToken.None);
            StatusChanged?.Invoke(
                this,
                status with
                {
                    NotificationSequence = ++_sequence,
                    ChangeKind = RepositoryChangeKind.Worktree,
                }
            );
        }

        public Task<GitAvailability> GetAvailabilityAsync(CancellationToken cancellationToken) =>
            inner.GetAvailabilityAsync(cancellationToken);

        public Task<WorkspaceStatus> GetStatusAsync(CancellationToken cancellationToken) =>
            inner.GetStatusAsync(cancellationToken);

        public Task<IReadOnlyList<CommitInfo>> GetHistoryAsync(
            int skip,
            int take,
            CancellationToken cancellationToken
        ) => inner.GetHistoryAsync(skip, take, cancellationToken);

        public Task<IReadOnlyList<FileChange>> GetCommitFilesAsync(string sha, CancellationToken cancellationToken) =>
            inner.GetCommitFilesAsync(sha, cancellationToken);

        public Task<string> GetDiffAsync(string sha, string? path, CancellationToken cancellationToken) =>
            inner.GetDiffAsync(sha, path, cancellationToken);

        public Task<IReadOnlyList<BranchInfo>> GetBranchesAsync(CancellationToken cancellationToken) =>
            inner.GetBranchesAsync(cancellationToken);

        public Task<IReadOnlyList<RemoteInfo>> GetRemotesAsync(CancellationToken cancellationToken) =>
            inner.GetRemotesAsync(cancellationToken);

        public Task<IReadOnlyDictionary<string, byte[]?>> ReadFilesAsync(
            ProjectRevision revision,
            IReadOnlyCollection<string> paths,
            CancellationToken cancellationToken
        ) => inner.ReadFilesAsync(revision, paths, cancellationToken);

        public Task<IReadOnlyList<FileChange>> GetChangesAgainstWorkingTreeAsync(
            ProjectRevision revision,
            CancellationToken cancellationToken
        ) => inner.GetChangesAgainstWorkingTreeAsync(revision, cancellationToken);

        public async Task<IReadOnlyList<FileChange>> GetChangesBetweenAsync(
            ProjectRevision from,
            ProjectRevision to,
            CancellationToken cancellationToken
        )
        {
            ChangesBetweenCalls++;
            if (HoldNextChangesBetween is { } hold)
            {
                HoldNextChangesBetween = null;
                await hold(cancellationToken);
            }

            return await inner.GetChangesBetweenAsync(from, to, cancellationToken);
        }

        public Task<string> GetDiffAgainstWorkingTreeAsync(
            ProjectRevision revision,
            string path,
            CancellationToken cancellationToken
        ) => inner.GetDiffAgainstWorkingTreeAsync(revision, path, cancellationToken);

        public void Dispose() => inner.Dispose();
    }

    private sealed class RecordingSceneLocator : ISceneLocator
    {
        public List<(SceneLocation Location, SceneLocateOptions Options)> Calls { get; } = [];

        public void Locate(SceneLocation location, SceneLocateOptions options) => Calls.Add((location, options));
    }
}
