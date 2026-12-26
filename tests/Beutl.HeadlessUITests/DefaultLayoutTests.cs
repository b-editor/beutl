using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Editor.Components.DockLayoutTab;
using Beutl.Editor.Components.ElementPropertyTab;
using Beutl.Editor.Components.FileBrowserTab;
using Beutl.Editor.Components.LibraryTab;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Extensibility;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Dock;
using Dock.Model.Controls;
using Dock.Model.Core;
using PaneStack = Dock.Controls.ProportionalStackPanel.ProportionalStackPanel;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class DefaultLayoutTests
{
    [AvaloniaTest]
    public async Task Landscape_scene_uses_landscape_default_layout()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("layout-landscape", 1920, 1080);

        IRootDock root = editor.DockHost.Layout.Value;
        var docks = BeutlDockFactory.Traverse(root).OfType<IDock>().ToList();

        var rootSplit = docks.Single(d => d.Id == DockIds.RootSplit);
        Assert.That(((IProportionalDock)rootSplit).Orientation, Is.EqualTo(Orientation.Vertical));

        // Landscape: tools | preview | properties on top, timeline below.
        Assert.That(docks.Any(d => d.Id == DockIds.TopSplit), Is.True);
        Assert.That(docks.Any(d => d.Id == DockIds.RightColumn), Is.False);
        Assert.That(docks.Any(d => d.Id == DockIds.ToolsRow), Is.False);

        Assert.That(GetToolDockIds(editor, typeof(LibraryTabExtension)), Does.Contain(DockIds.Left));
        Assert.That(GetToolDockIds(editor, typeof(FileBrowserTabExtension)), Does.Contain(DockIds.Left));
        Assert.That(GetToolDockIds(editor, typeof(ElementPropertyTabExtension)), Does.Contain(DockIds.Right));
        Assert.That(GetToolDockIds(editor, typeof(TimelineTabExtension)), Does.Contain(DockIds.Bottom));
    }

    [AvaloniaTest]
    public async Task Portrait_scene_uses_portrait_default_layout()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("layout-portrait", 1080, 1920);

        IRootDock root = editor.DockHost.Layout.Value;
        var docks = BeutlDockFactory.Traverse(root).OfType<IDock>().ToList();

        var rootSplit = docks.Single(d => d.Id == DockIds.RootSplit);
        Assert.That(((IProportionalDock)rootSplit).Orientation, Is.EqualTo(Orientation.Horizontal));

        // Portrait: preview on the left, tools | properties on top right, timeline below.
        var rightColumn = docks.Single(d => d.Id == DockIds.RightColumn);
        Assert.That(((IProportionalDock)rightColumn).Orientation, Is.EqualTo(Orientation.Vertical));

        var toolsRow = docks.Single(d => d.Id == DockIds.ToolsRow);
        Assert.That(((IProportionalDock)toolsRow).Orientation, Is.EqualTo(Orientation.Horizontal));
        Assert.That(docks.Any(d => d.Id == DockIds.TopSplit), Is.False);

        // Preview : tools column = 1 : 2 (proportions are normalized by the dock panel).
        var playerDock = docks.OfType<IToolDock>().Single(d => d.Id == DockIds.Player);
        Assert.That(playerDock.Proportion, Is.EqualTo(0.5));
        Assert.That(rightColumn.Proportion, Is.EqualTo(1.0));

        Assert.That(GetToolDockIds(editor, typeof(LibraryTabExtension)), Does.Contain(DockIds.Left));
        Assert.That(GetToolDockIds(editor, typeof(FileBrowserTabExtension)), Does.Contain(DockIds.Left));
        Assert.That(GetToolDockIds(editor, typeof(ElementPropertyTabExtension)), Does.Contain(DockIds.Right));
        Assert.That(GetToolDockIds(editor, typeof(TimelineTabExtension)), Does.Contain(DockIds.Bottom));
    }

    // The project list and the agent have one half of a window as wide as a MacBook's screen, and the preview has the other.
    // In a larger window the preview is twice as wide as the agent. The timeline is low, and its layer headers are only just
    // wide enough for the name, also at a scale that rounds that width down.
    [AvaloniaTest]
    [TestCase(1470, 923, 1, 256, true)]
    [TestCase(1728, 1084, 17.0 / 12, 300, true)]
    [TestCase(1920, 1040, 1, 256, false)]
    public async Task Agent_layout_shares_the_window_between_the_agent_and_the_preview(
        double width,
        double height,
        double scaling,
        double projectListWidth,
        bool inTheMiddle
    )
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1, withViews: true);
        ViewConfig viewConfig = TestShell.Configuration.ViewConfig;
        double previousListWidth = viewConfig.ProjectListWidth.Value;
        try
        {
            viewConfig.ProjectListWidth.Value = projectListWidth;
            Window window = windows.WindowOf(windows[0]);
            (window.Width, window.Height) = (width, height);
            window.SetRenderScaling(scaling);
            await TwoMainWindows.OpenProjectAsync(windows[0], TwoMainWindows.WriteProject("layout-agent"));
            EditViewModel editor = TwoMainWindows.EditorOf(windows[0]);

            editor.DockHost.ApplyBuiltInLayout(BuiltInDockLayout.Agent);
            FrameClock.SkipMotion(window);
            HeadlessCapture.SaveIfRequested(window, nameof(DefaultLayoutTests), $"agent-{width}x{height}");

            Rect agent = PaneBounds(window, editor, DockAnchor.Left);
            Rect preview = PaneBounds(window, editor, DockAnchor.Player);
            Rect timeline = PaneBounds(window, editor, DockAnchor.Bottom);
            LayerHeader header = window.GetVisualDescendants().OfType<LayerHeader>().First();
            Assert.Multiple(() =>
            {
                Assert.That(agent.X, Is.GreaterThan(projectListWidth), "The project list is open.");
                if (inTheMiddle)
                    Assert.That((agent.Right + preview.X) / 2, Is.EqualTo(width / 2).Within(2));
                else
                    Assert.That(preview.Width / agent.Width, Is.EqualTo(2).Within(0.01));
                Assert.That(timeline.Height / (preview.Height + timeline.Height), Is.EqualTo(0.4).Within(0.01));
                Assert.That(header.HeaderLayout, Is.EqualTo(LayerHeaderLayout.Name));
                Assert.That(header.Bounds.Width, Is.LessThan(LayerHeader.NameMinWidth + 2));
            });
        }
        finally
        {
            viewConfig.ProjectListWidth.Value = previousListWidth;
        }
    }

    // In a window this narrow the project list opens over the editor and takes none of its width.
    [AvaloniaTest]
    public async Task Agent_layout_halves_a_narrow_window_without_room_for_the_project_list()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1);
        windows.WindowOf(windows[0]).Width = ProjectListViewModel.AutoHideWidth - 1;
        await TwoMainWindows.OpenProjectAsync(windows[0], TwoMainWindows.WriteProject("layout-agent-narrow"));
        DockHostViewModel dock = TwoMainWindows.EditorOf(windows[0]).DockHost;

        dock.ApplyBuiltInLayout(BuiltInDockLayout.Agent);

        Assert.That(dock.Factory.GetAnchoredDock(DockAnchor.Left)!.Proportion, Is.EqualTo(0.5));
    }

    // The room a dock gets from the split holding it.
    private static Rect PaneBounds(Window window, EditViewModel editor, DockAnchor anchor)
    {
        IToolDock dock = editor.DockHost.Factory.GetAnchoredDock(anchor)!;
        ContentPresenter pane = window
            .GetVisualDescendants()
            .OfType<ContentPresenter>()
            .Single(presenter => ReferenceEquals(presenter.Content, dock) && presenter.GetVisualParent() is PaneStack);
        return new Rect(pane.TranslatePoint(default, window)!.Value, pane.Bounds.Size);
    }

    private static string[] GetToolDockIds(EditViewModel editor, Type extensionType)
    {
        IRootDock root = editor.DockHost.Layout.Value;
        return BeutlDockFactory
            .Traverse(root)
            .OfType<BeutlToolDockable>()
            .Where(tool => tool.ToolContext.Extension.GetType() == extensionType)
            .Select(tool => FindToolDockId(root, tool))
            .OfType<string>()
            .ToArray();
    }

    private static string? FindToolDockId(IDockable root, BeutlToolDockable tool)
    {
        foreach (var dock in BeutlDockFactory.Traverse(root).OfType<IToolDock>())
        {
            if (dock.VisibleDockables?.Contains(tool) == true)
                return dock.Id;
        }
        return null;
    }
}
