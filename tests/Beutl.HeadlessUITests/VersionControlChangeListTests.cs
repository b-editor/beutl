using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Controls;
using Beutl.Editor.Components.VersionControlTab.ViewModels;
using Beutl.Editor.Components.VersionControlTab.Views;
using Beutl.Editor.Services;
using Beutl.Editor.VersionControl;
using Beutl.Editor.VersionControl.Changes;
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

// The Version Control tab with the changes since the last version open, in the right dock's narrow layout and in the
// wide one: an added element, a removed one, a move and a rename, a color with swatches, key frames, and other files
// with a line diff open.
[TestFixture]
public class VersionControlChangeListTests
{
    private const string HeadSha = "0123456789abcdef0123456789abcdef01234567";

    [AvaloniaTest]
    [TestCase(370, false)]
    [TestCase(370, true)]
    [TestCase(900, false)]
    [TestCase(900, true)]
    public async Task The_change_list_shows_each_kind_of_change(int width, bool light)
    {
        await TestReset.ResetShellAsync();
        string root = Path.Combine(BeutlHomeIsolation.CurrentHome!, $"version-changes-{Guid.NewGuid():N}");
        using ChangeListFixture fixture = await ChangeListFixture.CreateAsync(root);
        VersionControlTabViewModel model = fixture.ViewModel;
        var view = new VersionControlTabView { DataContext = model };
        var window = new Window
        {
            Content = view,
            Width = width,
            Height = 760,
            RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark,
        };
        string theme = light ? "light" : "dark";
        try
        {
            window.Show();
            model.IsSelected.Value = true;
            await model.WorkingChangesComputation;
            HeadlessTestHelpers.Render(3);
            Assert.That(view.IsNarrowLayout, Is.EqualTo(width < 600));

            VersionControlHistoryView history = view.FindControl<VersionControlHistoryView>(
                view.IsNarrowLayout ? "NarrowHistoryRoot" : "WideHistoryView"
            )!;
            ListBox pinned = history.FindControl<ListBox>("WorkingChangesList")!;
            var pinnedRow = (ListBoxItem)pinned.ContainerFromIndex(0)!;
            TextBlock pinnedSummary = Find<TextBlock>(pinnedRow, "WorkingChangesSummaryText");
            Assert.Multiple(() =>
            {
                Assert.That(pinned.IsEffectivelyVisible, Is.True);
                Assert.That(pinnedSummary.Text, Is.EqualTo(model.WorkingChanges.Summary.Value).And.Not.Empty);
                Assert.That(IsTrimmed(pinnedSummary), Is.False, pinnedSummary.Text);
            });
            if (view.IsNarrowLayout)
            {
                HeadlessCapture.SaveIfRequested(
                    window,
                    nameof(VersionControlChangeListTests),
                    $"{width}-{theme}-history"
                );
            }

            HeadlessTestHelpers.Click(pinnedRow, ticks: 3);
            Assert.That(model.IsWorkingChangesSelected.Value, Is.True);
            VersionChangeListView list = view.FindControl<VersionChangeListView>(
                view.IsNarrowLayout ? "NarrowWorkingChangesView" : "WideWorkingChangesView"
            )!;
            Assert.That(list.IsEffectivelyVisible, Is.True);
            if (view.IsNarrowLayout)
            {
                await DrillDownPanelTests.UntilSettled(view.FindControl<DrillDownPanel>("NarrowLayoutRoot")!);
                Assert.That(model.ShowingDetail.Value, Is.True);
                VersionControlDetailHeaderView header = view.FindControl<VersionControlDetailHeaderView>(
                    "NarrowDetailHeader"
                )!;
                Assert.That(
                    header.FindControl<TextBlock>("CommitMessageText")!.Text,
                    Is.EqualTo(Beutl.Language.Strings.VersionChange_SinceLastVersion)
                );
            }

            VersionChangeFileRowViewModel project = model
                .WorkingChanges.Rows.OfType<VersionChangeFileRowViewModel>()
                .Single(row => row.Path == "project.bep");
            project.IsDiffExpanded.Value = true;
            await project.DiffLoad;
            HeadlessTestHelpers.Render(3);

            ListBox changeList = list.FindControl<ListBox>("ChangeList")!;
            Assert.That(changeList.GetRealizedContainers().Count(), Is.GreaterThanOrEqualTo(8));
            for (int i = 0; i < 8; i++)
            {
                Assert.That(
                    changeList.ContainerFromIndex(i),
                    Is.Not.Null.And.Property(nameof(Visual.IsEffectivelyVisible)).True,
                    $"row {i}"
                );
            }

            AssertValuesFit(changeList, model, ProjectChangeKind.PropertyChanged);
            AssertValuesFit(changeList, model, ProjectChangeKind.ElementSettingChanged);
            // Away from the rows, so no row shows the pointer over it.
            window.MouseMove(new Point(width - 2, 2));
            changeList.ScrollIntoView(0);
            HeadlessTestHelpers.Render(3);
            HeadlessCapture.SaveIfRequested(window, nameof(VersionControlChangeListTests), $"{width}-{theme}-list");

            ScrollViewer scroller = changeList.GetVisualDescendants().OfType<ScrollViewer>().First();
            for (int i = 0; i < 3; i++)
            {
                scroller.ScrollToEnd();
                HeadlessTestHelpers.Render(3);
            }

            var projectRow = (ListBoxItem)changeList.ContainerFromItem(project)!;
            Assert.That(
                projectRow.TranslatePoint(new Point(0, projectRow.Bounds.Height), changeList)!.Value.Y,
                Is.LessThanOrEqualTo(changeList.Bounds.Height + 0.5)
            );
            ItemsControl diff = Find<ItemsControl>(projectRow, "DiffLineList");
            Assert.That(diff.GetRealizedContainers().Count(), Is.EqualTo(fixture.Diff.Split('\n').Length));
            HeadlessCapture.SaveIfRequested(window, nameof(VersionControlChangeListTests), $"{width}-{theme}-files");
        }
        finally
        {
            view.DataContext = null;
            window.Close();
        }
    }

    // A click and Enter locate with no option, so only the timeline comes to the front; each button locates once with its
    // own option. A refresh keeps an open diff's lines and the scroll position, whether the changes stayed or not.
    [AvaloniaTest]
    public async Task Clicks_locate_once_and_refreshes_keep_the_list_in_place()
    {
        await TestReset.ResetShellAsync();
        string root = Path.Combine(BeutlHomeIsolation.CurrentHome!, $"version-changes-{Guid.NewGuid():N}");
        using ChangeListFixture fixture = await ChangeListFixture.CreateAsync(root);
        VersionControlTabViewModel model = fixture.ViewModel;
        var view = new VersionControlTabView { DataContext = model };
        var window = new Window
        {
            Content = view,
            Width = 370,
            Height = 760,
            RequestedThemeVariant = ThemeVariant.Dark,
        };
        try
        {
            window.Show();
            model.IsSelected.Value = true;
            model.OpenWorkingChangesDetail();
            await model.WorkingChangesComputation;
            await DrillDownPanelTests.UntilSettled(view.FindControl<DrillDownPanel>("NarrowLayoutRoot")!);
            VersionChangeListView list = view.FindControl<VersionChangeListView>("NarrowWorkingChangesView")!;
            ListBox changeList = list.FindControl<ListBox>("ChangeList")!;
            VersionChangeItemRowViewModel color = FindItem(model, ProjectChangeKind.PropertyChanged);
            VersionChangeItemRowViewModel keyFrame = FindItem(model, ProjectChangeKind.KeyFrameAdded);

            HeadlessTestHelpers.Click(Find<TextBlock>(Realize(changeList, color), "ChangeTitleText"), ticks: 3);
            Assert.That(fixture.Locator.Calls, Is.EqualTo(new[] { SceneLocateOptions.None }));
            fixture.Locator.Calls.Clear();
            HeadlessTestHelpers.Click(Find<Button>(Realize(changeList, color), "RevealPropertiesButton"), ticks: 3);
            Assert.That(fixture.Locator.Calls, Is.EqualTo(new[] { SceneLocateOptions.RevealProperties }));
            fixture.Locator.Calls.Clear();
            HeadlessTestHelpers.Click(Find<Button>(Realize(changeList, keyFrame), "OpenGraphEditorButton"), ticks: 3);
            Assert.That(fixture.Locator.Calls, Is.EqualTo(new[] { SceneLocateOptions.OpenGraphEditor }));
            fixture.Locator.Calls.Clear();
            ListBoxItem colorRow = Realize(changeList, color);
            Assert.That(colorRow.Focus(), Is.True);
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
            window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
            HeadlessTestHelpers.Render(3);
            Assert.That(fixture.Locator.Calls, Is.EqualTo(new[] { SceneLocateOptions.None }));

            VersionChangeFileRowViewModel project = model
                .WorkingChanges.Rows.OfType<VersionChangeFileRowViewModel>()
                .Single(row => row.Path == "project.bep");
            project.IsDiffExpanded.Value = true;
            await project.DiffLoad;
            model.WorkingChanges.SelectedRow.Value = color;
            ScrollViewer scroller = changeList.GetVisualDescendants().OfType<ScrollViewer>().First();
            for (int i = 0; i < 3; i++)
            {
                scroller.ScrollToEnd();
                HeadlessTestHelpers.Render(3);
            }

            Vector offset = scroller.Offset;
            Assert.That(offset.Y, Is.GreaterThan(0));
            // Rows shown below the change, which must not move. The offset itself may follow the estimated height of the
            // rows above, which the list does not show.
            string[] shownKeys = ["file:assets/background.png", "file:project.bep"];
            double[] shownTops = [.. shownKeys.Select(key => Top(changeList, model, key))];
            int diffResets = 0;
            project.DiffLines.CollectionChanged += (_, _) => diffResets++;
            VersionChangeRowViewModel[] rows = [.. model.WorkingChanges.Rows];

            // Nothing changed: the same rows stay, and the diff read again is the same.
            fixture.RaiseStatus();
            await model.WorkingChangesComputation;
            await project.DiffLoad;
            HeadlessTestHelpers.Render(3);
            Assert.Multiple(() =>
            {
                Assert.That(model.WorkingChanges.Rows.Count, Is.EqualTo(rows.Length));
                Assert.That(
                    model.WorkingChanges.Rows.Zip(rows).All(pair => ReferenceEquals(pair.First, pair.Second)),
                    Is.True
                );
                Assert.That(diffResets, Is.Zero);
                Assert.That(scroller.Offset, Is.EqualTo(offset));
            });

            // The card changed again: the rows take the new changes where they are, and the color row shows the new value.
            ((SolidColorBrush)((RectShape)fixture.Card.Objects[0]).Fill.Value!).Color.Value = Colors.Blue;
            fixture.WriteCard(DateTime.UtcNow.AddMinutes(1));
            fixture.RaiseStatus();
            await model.WorkingChangesComputation;
            await project.DiffLoad;
            HeadlessTestHelpers.Render(3);
            Assert.Multiple(() =>
            {
                Assert.That(
                    model.WorkingChanges.Rows.Zip(rows).All(pair => ReferenceEquals(pair.First, pair.Second)),
                    Is.True
                );
                Assert.That(color.NewText, Is.EqualTo("#0000FF"));
                Assert.That(model.WorkingChanges.SelectedRow.Value, Is.SameAs(color));
                Assert.That(diffResets, Is.Zero);
                Assert.That(shownKeys.Select(key => Top(changeList, model, key)), Is.EqualTo(shownTops).Within(1));
            });

            // A row on screen shows its new value in the same container.
            ListBoxItem colorContainer = Realize(changeList, color);
            TextBlock newValue = Find<TextBlock>(colorContainer, "NewValueText");
            Assert.That(newValue.Text, Is.EqualTo("#0000FF"));
            ((SolidColorBrush)((RectShape)fixture.Card.Objects[0]).Fill.Value!).Color.Value = Color.FromRgb(0, 0xFF, 0);
            fixture.WriteCard(DateTime.UtcNow.AddMinutes(2));
            fixture.RaiseStatus();
            await model.WorkingChangesComputation;
            HeadlessTestHelpers.Render(3);
            Assert.That(changeList.ContainerFromItem(color), Is.SameAs(colorContainer));
            Assert.That(newValue.Text, Is.EqualTo("#00FF00"));
        }
        finally
        {
            view.DataContext = null;
            window.Close();
        }
    }

    private static VersionChangeItemRowViewModel FindItem(VersionControlTabViewModel model, ProjectChangeKind kind) =>
        model.WorkingChanges.Rows.OfType<VersionChangeItemRowViewModel>().First(item => item.Change.Kind == kind);

    private static double Top(ListBox list, VersionControlTabViewModel model, string key)
    {
        VersionChangeRowViewModel row = model.WorkingChanges.Rows.Single(row => row.Key == key);
        var container = (ListBoxItem)list.ContainerFromItem(row)!;
        return container.TranslatePoint(default, list)!.Value.Y;
    }

    private static ListBoxItem Realize(ListBox list, object item)
    {
        list.ScrollIntoView(item);
        HeadlessTestHelpers.Render(3);
        return (ListBoxItem)list.ContainerFromItem(item)!;
    }

    // A color keeps its swatches and its whole value; a long value gives way inside the row, never past its buttons.
    private static void AssertValuesFit(ListBox changeList, VersionControlTabViewModel model, ProjectChangeKind kind)
    {
        VersionChangeItemRowViewModel row = model
            .WorkingChanges.Rows.OfType<VersionChangeItemRowViewModel>()
            .First(item => item.Change.Kind == kind);
        changeList.ScrollIntoView(row);
        HeadlessTestHelpers.Render(3);
        var container = (ListBoxItem)changeList.ContainerFromItem(row)!;
        TextBlock oldValue = Find<TextBlock>(container, "OldValueText");
        TextBlock newValue = Find<TextBlock>(container, "NewValueText");
        Button reveal = Find<Button>(container, "RevealPropertiesButton");
        double right = reveal.TranslatePoint(default, container)!.Value.X;
        Assert.Multiple(() =>
        {
            foreach (TextBlock value in new[] { oldValue, newValue })
            {
                Point origin = value.TranslatePoint(default, container)!.Value;
                Assert.That(value.IsEffectivelyVisible, Is.True, value.Name);
                Assert.That(value.Bounds.Width, Is.GreaterThan(0), value.Name);
                Assert.That(origin.X + value.Bounds.Width, Is.LessThanOrEqualTo(right + 0.5), value.Name);
                Assert.That(
                    value.TranslatePoint(new Point(value.Bounds.Width, 0), changeList)!.Value.X,
                    Is.LessThanOrEqualTo(changeList.Bounds.Width),
                    value.Name
                );
            }

            if (row.HasOldSwatch)
            {
                Assert.That(IsTrimmed(oldValue) || IsTrimmed(newValue), Is.False, "A color value was trimmed.");
                Assert.That(Find<Border>(container, "OldSwatch").Bounds.Width, Is.EqualTo(10));
                Assert.That(Find<Border>(container, "NewSwatch").Bounds.Width, Is.EqualTo(10));
            }
        });
    }

    private static bool IsTrimmed(TextBlock text) => text.TextLayout.TextLines.Any(line => line.HasCollapsed);

    private static T Find<T>(Visual root, string name)
        where T : Control => root.GetVisualDescendants().OfType<T>().First(control => control.Name == name);

    private sealed class ChangeListFixture : IDisposable
    {
        private readonly ReactivePropertySlim<IProjectVersionControlService?> _source;
        private readonly IReadOnlyList<FileChange> _changes;
        private long _sequence;

        private ChangeListFixture(
            VersionControlTabViewModel viewModel,
            ReactivePropertySlim<IProjectVersionControlService?> source,
            Mock<IProjectVersionControlService> service,
            RecordingSceneLocator locator,
            IReadOnlyList<FileChange> changes,
            string root,
            Element card,
            string diff
        )
        {
            ViewModel = viewModel;
            _source = source;
            Service = service;
            Locator = locator;
            _changes = changes;
            Root = root;
            Card = card;
            Diff = diff;
        }

        public VersionControlTabViewModel ViewModel { get; }

        public Mock<IProjectVersionControlService> Service { get; }

        public RecordingSceneLocator Locator { get; }

        public string Root { get; }

        public Element Card { get; }

        public string Diff { get; }

        // A worktree notification, as the watcher raises after a save.
        public void RaiseStatus() =>
            Service.Raise(
                x => x.StatusChanged += null,
                Service.Object,
                new WorkspaceStatus("main", 0, 0, _changes, false)
                {
                    HeadCommit = HeadSha,
                    NotificationSequence = ++_sequence,
                    ChangeKind = RepositoryChangeKind.Worktree,
                }
            );

        public void WriteCard(DateTime lastWriteTimeUtc)
        {
            string path = Path.Combine(Root, "scene", "intro-card.belm");
            File.WriteAllBytes(path, ToBytes(Card));
            File.SetLastWriteTimeUtc(path, lastWriteTimeUtc);
        }

        public static async Task<ChangeListFixture> CreateAsync(string root)
        {
            Directory.CreateDirectory(Path.Combine(root, "scene"));
            var scene = new Scene(1920, 1080, "Main")
            {
                Uri = new Uri(Path.Combine(root, "scene", "main.scene")),
                FrameRate = { Value = new Rational(30) },
            };
            var oldFiles = new Dictionary<string, byte[]?>(StringComparer.Ordinal);
            var changes = new List<FileChange>();

            // A card whose color changed and whose width gained and changed key frames.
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
            oldFiles["scene/intro-card.belm"] = ToBytes(card);
            ((SolidColorBrush)cardShape.Fill.Value!).Color.Value = Color.FromRgb(0xFF, 0x57, 0x33);
            width.KeyFrames.Add(
                new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(2) }, Value = { Value = 640 } }
            );
            ((KeyFrame<float>)width.KeyFrames[1]).Value.Value = 520;
            Write(root, "scene/intro-card.belm", card, changes, FileChangeStatus.Modified);

            // A lower third that moved to a later time and another layer, and got a longer name.
            Element lowerThird = CreateElement("Lower third", 2, 4, 3, Color.FromRgb(0x22, 0xC5, 0x5E));
            lowerThird.AddObject(new EllipseShape());
            scene.Children.Add(lowerThird);
            oldFiles["scene/lower-third.belm"] = ToBytes(lowerThird);
            lowerThird.Start.Value = MediaTime.FromSeconds(5);
            lowerThird.ZIndex.Value = 3;
            lowerThird.Name.Value = "Lower third with the speaker's name and title";
            Write(root, "scene/lower-third.belm", lowerThird, changes, FileChangeStatus.Modified);

            // A logo that was added, and a caption that was removed.
            Element logo = CreateElement("Logo", 1, 6, 2, Color.FromRgb(0xA8, 0x55, 0xF7));
            logo.AddObject(new RectShape());
            scene.Children.Add(logo);
            Write(root, "scene/logo.belm", logo, changes, FileChangeStatus.Added);
            Element caption = CreateElement("Old caption", 4, 8, 2, Color.FromRgb(0xF5, 0x9E, 0x0B));
            caption.AddObject(new RectShape());
            oldFiles["scene/old-caption.belm"] = ToBytes(caption);
            changes.Add(new FileChange("scene/old-caption.belm", FileChangeStatus.Deleted));

            // Other files: the project file, whose diff is shown, and an image.
            oldFiles["project.bep"] = Encoding.UTF8.GetBytes("{}");
            await File.WriteAllTextAsync(Path.Combine(root, "project.bep"), "{ }");
            changes.Add(new FileChange("project.bep", FileChangeStatus.Modified));
            changes.Add(new FileChange("assets/background.png", FileChangeStatus.Added));
            string diff = string.Join(
                '\n',
                "diff --git a/project.bep b/project.bep",
                "index 3f2a1c0..9b8e7d4 100644",
                "--- a/project.bep",
                "+++ b/project.bep",
                "@@ -2,4 +2,4 @@",
                "   \"appVersion\": \"2.0.0\",",
                "-  \"framerate\": 30,",
                "+  \"framerate\": 60,",
                "   \"samplerate\": 48000,"
            );

            var service = new Mock<IProjectVersionControlService>();
            Mock<IProjectRevisionReader> reader = service.As<IProjectRevisionReader>();
            service.SetupGet(x => x.Repository).Returns(new RepositoryInfo(root, root));
            service
                .Setup(x => x.GetAvailabilityAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new GitAvailability(GitAvailabilityState.Installed, "git", new Version(2, 50), false));
            service
                .Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new WorkspaceStatus("main", 0, 0, changes, false) { HeadCommit = HeadSha });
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
                        "1234567890abcdef1234567890abcdef12345678",
                        "1234567",
                        "Add the lower third",
                        "Editor",
                        DateTimeOffset.UtcNow.AddHours(-2),
                        SnapshotKind.Manual
                    ),
                ]);
            reader
                .Setup(x =>
                    x.GetChangesAgainstWorkingTreeAsync(It.IsAny<ProjectRevision>(), It.IsAny<CancellationToken>())
                )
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
            reader
                .Setup(x =>
                    x.GetDiffAgainstWorkingTreeAsync(
                        It.IsAny<ProjectRevision>(),
                        "project.bep",
                        It.IsAny<CancellationToken>()
                    )
                )
                .ReturnsAsync(diff);

            var locator = new RecordingSceneLocator();
            Mock<IEditorContext> context = TestShell.CreateEditorContextMock();
            context.Setup(x => x.GetService(typeof(Scene))).Returns(scene);
            context.Setup(x => x.GetService(typeof(ISceneLocator))).Returns(locator);
            var source = new ReactivePropertySlim<IProjectVersionControlService?>(service.Object);
            var viewModel = new VersionControlTabViewModel(
                Mock.Of<ToolTabExtension>(),
                context.Object,
                source,
                Mock.Of<IProjectVersionControlCoordinator>(),
                action => action()
            );
            await viewModel.Initialization;
            return new ChangeListFixture(viewModel, source, service, locator, changes, root, card, diff);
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

        private static void Write(
            string root,
            string path,
            Element element,
            List<FileChange> changes,
            FileChangeStatus status
        )
        {
            File.WriteAllBytes(Path.Combine(root, path), ToBytes(element));
            changes.Add(new FileChange(path, status));
        }

        public void Dispose()
        {
            ViewModel.Dispose();
            _source.Dispose();
        }
    }

    private sealed class RecordingSceneLocator : ISceneLocator
    {
        public List<SceneLocateOptions> Calls { get; } = [];

        public void Locate(SceneLocation location, SceneLocateOptions options) => Calls.Add(options);
    }
}
