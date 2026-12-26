using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Controls;
using Beutl.Editor.Components.VersionControlTab.ViewModels;
using Beutl.Editor.Components.VersionControlTab.Views;
using Beutl.Editor.Services;
using Beutl.Editor.VersionControl;
using Beutl.Extensibility;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Testing.Headless;
using Moq;
using Reactive.Bindings;
using TextBlock = Avalonia.Controls.TextBlock;

namespace Beutl.HeadlessUITests;

// The Version Control tab with a version selected, in the right dock's narrow layout and in the wide one: the switch
// between the changes the version recorded and its difference from now, the note on the checked-out version, and the
// list under them.
[TestFixture]
public class VersionControlCommitChangesViewTests
{
    private const string HeadSha = "0123456789abcdef0123456789abcdef01234567";
    private const string OlderSha = "1234567890abcdef1234567890abcdef12345678";

    [AvaloniaTest]
    [TestCase(370, false)]
    [TestCase(370, true)]
    [TestCase(900, false)]
    public async Task The_switch_shows_a_version_s_own_changes_and_its_difference_from_now(int width, bool light)
    {
        await TestReset.ResetShellAsync();
        string root = Path.Combine(BeutlHomeIsolation.CurrentHome!, $"version-commit-changes-{Guid.NewGuid():N}");
        using CommitChangesFixture fixture = await CommitChangesFixture.CreateAsync(root);
        VersionControlTabViewModel model = fixture.ViewModel;
        var view = new VersionControlTabView { DataContext = model };
        var window = new Window
        {
            Content = view,
            Width = width,
            Height = 760,
            RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark,
        };
        string name = $"{width}-{(light ? "light" : "dark")}";
        try
        {
            window.Show();
            model.IsSelected.Value = true;
            HeadlessTestHelpers.Render(3);
            Assert.That(view.IsNarrowLayout, Is.EqualTo(width < 600));

            await SelectCommitAsync(view, model, 0);
            VersionControlChangesView changes = FindChanges(view);
            TabStrip strip = changes.FindControl<TabStrip>("CommitChangesModeStrip")!;
            Assert.Multiple(() =>
            {
                Assert.That(model.CommitChangesMode.Value, Is.EqualTo(VersionCommitChangesMode.InThisVersion));
                Assert.That(strip.SelectedIndex, Is.Zero);
                Assert.That(changes.FindControl<Button>("RestoreButton")!.IsEffectivelyVisible, Is.True);
                Assert.That(changes.FindControl<Button>("RestoreToNewBranchButton")!.IsEffectivelyVisible, Is.True);
                Assert.That(changes.FindControl<TextBlock>("HeadCommitNote")!.IsEffectivelyVisible, Is.False);
            });
            AssertSwitchFits(view, strip);
            AssertRowsFit(changes, model, minimum: 8);
            HeadlessCapture.SaveIfRequested(
                window,
                nameof(VersionControlCommitChangesViewTests),
                $"{name}-in-this-version"
            );

            HeadlessTestHelpers.Click(changes.FindControl<TabStripItem>("FromNowItem")!, ticks: 3);
            Assert.That(model.CommitChangesMode.Value, Is.EqualTo(VersionCommitChangesMode.FromNow));
            await model.CommitChangesComputation;
            HeadlessTestHelpers.Render(3);
            TextBlock note = changes.FindControl<TextBlock>("HeadCommitNote")!;
            Assert.Multiple(() =>
            {
                Assert.That(model.CommitChanges.Content?.Revision, Is.EqualTo(new ProjectRevision.Commit(HeadSha)));
                Assert.That(strip.SelectedIndex, Is.EqualTo(1));
                Assert.That(note.IsEffectivelyVisible, Is.True);
                Assert.That(note.Text, Is.EqualTo(Beutl.Language.Strings.VersionChange_SameAsSinceLastVersion));
                Assert.That(IsTrimmed(note), Is.False);
                Assert.That(
                    note.TranslatePoint(new Point(note.Bounds.Width, note.Bounds.Height), view)!.Value.X,
                    Is.LessThanOrEqualTo(view.Bounds.Width)
                );
            });
            AssertSwitchFits(view, strip);
            AssertRowsFit(changes, model, minimum: 4);
            window.MouseMove(new Point(width - 2, 2));
            HeadlessTestHelpers.Render(3);
            HeadlessCapture.SaveIfRequested(window, nameof(VersionControlCommitChangesViewTests), $"{name}-from-now");

            // The mode stays for another version, and in the other layout.
            if (view.IsNarrowLayout)
            {
                HeadlessTestHelpers.Click(
                    view.FindControl<VersionControlDetailHeaderView>("NarrowDetailHeader")!
                        .FindControl<Button>("BackButton")!,
                    ticks: 3
                );
            }

            await SelectCommitAsync(view, model, 1);
            Assert.Multiple(() =>
            {
                Assert.That(model.CommitChangesMode.Value, Is.EqualTo(VersionCommitChangesMode.FromNow));
                Assert.That(model.CommitChanges.Content?.Revision, Is.EqualTo(new ProjectRevision.Commit(OlderSha)));
                Assert.That(
                    FindChanges(view).FindControl<TabStrip>("CommitChangesModeStrip")!.SelectedIndex,
                    Is.EqualTo(1)
                );
                Assert.That(FindChanges(view).FindControl<TextBlock>("HeadCommitNote")!.IsEffectivelyVisible, Is.False);
            });

            window.Width = view.IsNarrowLayout ? 900 : 370;
            HeadlessTestHelpers.Render(3);
            if (view.IsNarrowLayout)
            {
                model.ShowSelectedCommitDetail();
                HeadlessTestHelpers.Render(3);
            }

            Assert.Multiple(() =>
            {
                Assert.That(model.CommitChangesMode.Value, Is.EqualTo(VersionCommitChangesMode.FromNow));
                Assert.That(
                    FindChanges(view).FindControl<TabStrip>("CommitChangesModeStrip")!.SelectedIndex,
                    Is.EqualTo(1)
                );
                Assert.That(FindChanges(view).IsEffectivelyVisible, Is.True);
            });
        }
        finally
        {
            view.DataContext = null;
            window.Close();
        }
    }

    private static VersionControlChangesView FindChanges(VersionControlTabView view) =>
        view.FindControl<VersionControlChangesView>(view.IsNarrowLayout ? "NarrowChangesView" : "WideChangesView")!;

    // Clicks the version in the history, which the narrow layout opens over the history.
    private static async Task SelectCommitAsync(VersionControlTabView view, VersionControlTabViewModel model, int index)
    {
        DrillDownPanel narrow = view.FindControl<DrillDownPanel>("NarrowLayoutRoot")!;
        if (view.IsNarrowLayout)
            await DrillDownPanelTests.UntilSettled(narrow);
        VersionControlHistoryView history = view.FindControl<VersionControlHistoryView>(
            view.IsNarrowLayout ? "NarrowHistoryRoot" : "WideHistoryView"
        )!;
        ListBox commits = history.FindControl<ListBox>("CommitList")!;
        HeadlessTestHelpers.Click((ListBoxItem)commits.ContainerFromIndex(index)!, ticks: 3);
        Assert.That(model.SelectedCommit.Value, Is.SameAs(model.Commits[index]));
        await model.CommitChangesComputation;
        HeadlessTestHelpers.Render(3);
        if (view.IsNarrowLayout)
            await DrillDownPanelTests.UntilSettled(narrow);
        Assert.Multiple(() =>
        {
            Assert.That(model.CommitChanges.IsComputing.Value, Is.False);
            Assert.That(FindChanges(view).IsEffectivelyVisible, Is.True);
            Assert.That(
                FindChanges(view).FindControl<VersionChangeListView>("CommitChangeList")!.IsEffectivelyVisible,
                Is.True
            );
        });
    }

    // Both labels show in full, and the switch keeps inside the tab.
    private static void AssertSwitchFits(VersionControlTabView view, TabStrip strip)
    {
        Assert.That(strip.IsEffectivelyVisible, Is.True);
        Point right = strip.TranslatePoint(new Point(strip.Bounds.Width, 0), view)!.Value;
        Assert.That(right.X, Is.LessThanOrEqualTo(view.Bounds.Width - 7.5));
        foreach (TabStripItem item in strip.GetVisualDescendants().OfType<TabStripItem>())
        {
            TextBlock label = item.GetVisualDescendants().OfType<TextBlock>().Single();
            Point labelRight = label.TranslatePoint(new Point(label.Bounds.Width, 0), strip)!.Value;
            Assert.Multiple(() =>
            {
                Assert.That(label.Bounds.Width, Is.GreaterThan(0), label.Text);
                Assert.That(IsTrimmed(label), Is.False, label.Text);
                Assert.That(labelRight.X, Is.LessThanOrEqualTo(strip.Bounds.Width + 0.5), label.Text);
            });
        }
    }

    // The first rows are realized, shown, and inside the list.
    private static void AssertRowsFit(VersionControlChangesView changes, VersionControlTabViewModel model, int minimum)
    {
        ListBox list = changes
            .FindControl<VersionChangeListView>("CommitChangeList")!
            .FindControl<ListBox>("ChangeList")!;
        Assert.That(model.CommitChanges.Rows, Has.Count.GreaterThanOrEqualTo(minimum));
        for (int i = 0; i < minimum; i++)
        {
            var row = list.ContainerFromIndex(i) as ListBoxItem;
            Assert.That(row, Is.Not.Null, $"row {i}");
            Point topLeft = row!.TranslatePoint(default, list)!.Value;
            Assert.Multiple(() =>
            {
                Assert.That(row.IsEffectivelyVisible, Is.True, $"row {i}");
                Assert.That(row.Bounds.Height, Is.GreaterThan(0), $"row {i}");
                Assert.That(topLeft.X, Is.GreaterThanOrEqualTo(0), $"row {i}");
                Assert.That(topLeft.X + row.Bounds.Width, Is.LessThanOrEqualTo(list.Bounds.Width + 0.5), $"row {i}");
            });
            foreach (
                TextBlock text in row.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Where(text => text.IsEffectivelyVisible)
            )
            {
                Assert.That(
                    text.TranslatePoint(new Point(text.Bounds.Width, 0), list)!.Value.X,
                    Is.LessThanOrEqualTo(list.Bounds.Width + 0.5),
                    text.Text
                );
            }
        }
    }

    private static bool IsTrimmed(TextBlock text) => text.TextLayout.TextLines.Any(line => line.HasCollapsed);

    // Three states of a project: before the older version, the older version and HEAD, and the working tree on disk.
    // The older version adds a lower third and a caption. HEAD recolors the card and changes its width's key frames,
    // moves and renames the lower third, removes the caption and changes two other files. The working tree recolors
    // the card again and adds a logo.
    private sealed class CommitChangesFixture : IDisposable
    {
        private readonly ReactivePropertySlim<IProjectVersionControlService?> _source;

        private CommitChangesFixture(
            VersionControlTabViewModel viewModel,
            ReactivePropertySlim<IProjectVersionControlService?> source
        )
        {
            ViewModel = viewModel;
            _source = source;
        }

        public VersionControlTabViewModel ViewModel { get; }

        public static async Task<CommitChangesFixture> CreateAsync(string root)
        {
            Directory.CreateDirectory(Path.Combine(root, "scene"));
            var scene = new Scene(1920, 1080, "Main")
            {
                Uri = new Uri(Path.Combine(root, "scene", "main.scene")),
                FrameRate = { Value = new Rational(30) },
            };
            var beforeOlder = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var older = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var head = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var workingTree = new Dictionary<string, byte[]>(StringComparer.Ordinal);

            Element card = CreateElement("Intro card", 0, 0, 4, Color.FromRgb(0x3B, 0x82, 0xF6));
            var cardShape = new RectShape { Fill = { Value = new SolidColorBrush(Colors.White) } };
            card.AddObject(cardShape);
            var width = new KeyFrameAnimation<float>();
            width.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 320 } });
            width.KeyFrames.Add(
                new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = 480 } }
            );
            cardShape.Width.SetKeyFrameAnimation(width);
            scene.Children.Add(card);
            Element lowerThird = CreateElement("Lower third", 2, 4, 3, Color.FromRgb(0x22, 0xC5, 0x5E));
            lowerThird.AddObject(new EllipseShape());
            scene.Children.Add(lowerThird);
            Element caption = CreateElement("Old caption", 4, 8, 2, Color.FromRgb(0xF5, 0x9E, 0x0B));
            caption.AddObject(new RectShape());
            Element logo = CreateElement("Logo", 1, 6, 2, Color.FromRgb(0xA8, 0x55, 0xF7));
            logo.AddObject(new RectShape());

            beforeOlder["scene/intro-card.belm"] = ToBytes(card);
            beforeOlder["project.bep"] = Encoding.UTF8.GetBytes("{}");

            foreach ((string path, byte[] bytes) in beforeOlder)
            {
                older[path] = bytes;
            }

            older["scene/lower-third.belm"] = ToBytes(lowerThird);
            older["scene/old-caption.belm"] = ToBytes(caption);

            ((SolidColorBrush)cardShape.Fill.Value!).Color.Value = Color.FromRgb(0xFF, 0x57, 0x33);
            width.KeyFrames.Add(
                new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(2) }, Value = { Value = 640 } }
            );
            ((KeyFrame<float>)width.KeyFrames[1]).Value.Value = 520;
            lowerThird.Start.Value = MediaTime.FromSeconds(5);
            lowerThird.ZIndex.Value = 3;
            lowerThird.Name.Value = "Lower third with the speaker's name and title";
            head["scene/intro-card.belm"] = ToBytes(card);
            head["scene/lower-third.belm"] = ToBytes(lowerThird);
            head["project.bep"] = Encoding.UTF8.GetBytes("{ }");
            head["assets/background.png"] = [0x89, 0x50, 0x4E, 0x47];

            foreach ((string path, byte[] bytes) in head)
            {
                workingTree[path] = bytes;
            }

            ((SolidColorBrush)cardShape.Fill.Value!).Color.Value = Color.FromRgb(0x25, 0x63, 0xEB);
            scene.Children.Add(logo);
            workingTree["scene/intro-card.belm"] = ToBytes(card);
            workingTree["scene/logo.belm"] = ToBytes(logo);
            foreach ((string path, byte[] bytes) in workingTree)
            {
                string fullPath = Path.Combine(root, path);
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                await File.WriteAllBytesAsync(fullPath, bytes);
            }

            Dictionary<string, byte[]> Tree(ProjectRevision revision) =>
                revision switch
                {
                    ProjectRevision.Commit { Sha: OlderSha } => older,
                    ProjectRevision.ParentOf { Sha: OlderSha } => beforeOlder,
                    ProjectRevision.ParentOf { Sha: HeadSha } => older,
                    _ => head,
                };

            var service = new Mock<IProjectVersionControlService>();
            Mock<IProjectRevisionReader> reader = service.As<IProjectRevisionReader>();
            service.SetupGet(x => x.Repository).Returns(new RepositoryInfo(root, root));
            service
                .Setup(x => x.GetAvailabilityAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new GitAvailability(GitAvailabilityState.Installed, "git", new Version(2, 50), false));
            service
                .Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(
                    new WorkspaceStatus("main", 0, 0, Diff(head, workingTree), false) { HeadCommit = HeadSha }
                );
            service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
            service
                .Setup(x => x.GetHistoryAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([
                    new CommitInfo(
                        HeadSha,
                        HeadSha[..7],
                        "Adjust the intro timing",
                        "Editor",
                        DateTimeOffset.UtcNow.AddMinutes(-5),
                        SnapshotKind.Save
                    ),
                    new CommitInfo(
                        OlderSha,
                        OlderSha[..7],
                        "Add the lower third",
                        "Editor",
                        DateTimeOffset.UtcNow.AddHours(-2),
                        SnapshotKind.Manual
                    ),
                ]);
            service
                .Setup(x => x.GetCommitFilesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(
                    (string sha, CancellationToken _) =>
                        Diff(Tree(new ProjectRevision.ParentOf(sha)), Tree(new ProjectRevision.Commit(sha)))
                );
            reader
                .Setup(x =>
                    x.GetChangesBetweenAsync(
                        It.IsAny<ProjectRevision>(),
                        It.IsAny<ProjectRevision>(),
                        It.IsAny<CancellationToken>()
                    )
                )
                .ReturnsAsync(
                    (ProjectRevision from, ProjectRevision to, CancellationToken _) => Diff(Tree(from), Tree(to))
                );
            reader
                .Setup(x =>
                    x.GetChangesAgainstWorkingTreeAsync(It.IsAny<ProjectRevision>(), It.IsAny<CancellationToken>())
                )
                .ReturnsAsync((ProjectRevision revision, CancellationToken _) => Diff(Tree(revision), workingTree));
            reader
                .Setup(x =>
                    x.ReadFilesAsync(
                        It.IsAny<ProjectRevision>(),
                        It.IsAny<IReadOnlyCollection<string>>(),
                        It.IsAny<CancellationToken>()
                    )
                )
                .ReturnsAsync(
                    (ProjectRevision revision, IReadOnlyCollection<string> paths, CancellationToken _) =>
                        (IReadOnlyDictionary<string, byte[]?>)
                            paths.ToDictionary(
                                path => path,
                                path => Tree(revision).GetValueOrDefault(path),
                                StringComparer.Ordinal
                            )
                );

            Mock<IEditorContext> context = TestShell.CreateEditorContextMock();
            context.Setup(x => x.GetService(typeof(Scene))).Returns(scene);
            context.Setup(x => x.GetService(typeof(ISceneLocator))).Returns(Mock.Of<ISceneLocator>());
            var source = new ReactivePropertySlim<IProjectVersionControlService?>(service.Object);
            var viewModel = new VersionControlTabViewModel(
                Mock.Of<ToolTabExtension>(),
                context.Object,
                source,
                Mock.Of<IProjectVersionControlCoordinator>(),
                action => action()
            );
            await viewModel.Initialization;
            return new CommitChangesFixture(viewModel, source);
        }

        private static IReadOnlyList<FileChange> Diff(
            Dictionary<string, byte[]> before,
            Dictionary<string, byte[]> after
        )
        {
            var changes = new List<FileChange>();
            foreach (string path in before.Keys.Union(after.Keys).Order(StringComparer.Ordinal))
            {
                if (!before.TryGetValue(path, out byte[]? old))
                {
                    changes.Add(new FileChange(path, FileChangeStatus.Added));
                }
                else if (!after.TryGetValue(path, out byte[]? current))
                {
                    changes.Add(new FileChange(path, FileChangeStatus.Deleted));
                }
                else if (!old.AsSpan().SequenceEqual(current))
                {
                    changes.Add(new FileChange(path, FileChangeStatus.Modified));
                }
            }

            return changes;
        }

        private static Element CreateElement(string name, int layer, double start, double length, Color accent) =>
            new()
            {
                Name = { Value = name },
                ZIndex = { Value = layer },
                Start = { Value = MediaTime.FromSeconds(start) },
                Length = { Value = MediaTime.FromSeconds(length) },
                AccentColor = { Value = accent },
            };

        private static byte[] ToBytes(Element element) =>
            Encoding.UTF8.GetBytes(CoreSerializer.SerializeToJsonObject(element).ToJsonString());

        public void Dispose()
        {
            ViewModel.Dispose();
            _source.Dispose();
        }
    }
}
