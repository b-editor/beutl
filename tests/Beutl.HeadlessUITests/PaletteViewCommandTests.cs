using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Api.Services;
using Beutl.Editor;
using Beutl.Editor.Components.GraphEditorTab;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.Editor.Components.GraphEditorTab.Views;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.NodeGraphTab;
using Beutl.Editor.Components.NodeGraphTab.ViewModels;
using Beutl.Editor.Components.NodeGraphTab.Views;
using Beutl.Editor.Components.PathEditorTab.Views;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Graphics.Shapes;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.NodeGraph.Nodes.Utilities;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;

namespace Beutl.HeadlessUITests;

// Commands that a part of a tool tab's view runs, in the palette of the window.
[TestFixture, NonParallelizable]
public sealed class PaletteViewCommandTests
{
    private static readonly string[] s_prefixes = ["graphEditor.", "pathEditor.", "nodeGraph."];

    [AvaloniaTest]
    public async Task Reverse_from_the_palette_reverses_the_selected_keyframes()
    {
        await using Host host = await Host.OpenAsync("palette-graph");
        Assert.That(host.ListedIds(), Is.Empty, "no such tab is open");

        (GraphEditorTabViewModel tab, KeyFrameAnimation<float> animation) = await host.OpenGraphAsync();
        Assert.Multiple(() =>
        {
            Assert.That(host.Find("graphEditor.reverse").CanExecute(), Is.False, "nothing is selected");
            Assert.That(host.Find("graphEditor.fitAll").CanExecute(), Is.True);
            Assert.That(host.ListedIds(), Has.None.AnyOf("graphEditor.pan", "graphEditor.cancel", "graphEditor.undo", "graphEditor.redo"));
            Assert.That(host.ListedIds(), Has.All.StartsWith("graphEditor."));
        });

        await host.RunAsync("graphEditor.selectAll");
        await host.RunAsync("graphEditor.reverse");

        Assert.That(animation.KeyFrames.Select(key => (key.KeyTime.Value.ToSeconds(), (float)key.Value!)),
            Is.EqualTo(new[] { (0d, 30f), (3d, 20f), (4d, 10f) }));

        host.Editor.DockHost.OpenToolTabFromExtension(NodeGraphTabExtension.Instance, target: null);
        HeadlessTestHelpers.Render(3);
        Assert.That(host.ListedIds(), Has.None.StartsWith("graphEditor."), "the graph is behind another tab");
        Assert.That(tab.SelectedAnimation.Value, Is.Not.Null);
    }

    [AvaloniaTest]
    public async Task The_palette_gives_the_focus_to_the_flyout_that_a_command_opens()
    {
        await using Host host = await Host.OpenAsync("palette-flyout");
        await host.OpenGraphAsync();
        GraphEditorView view = host.View.GetVisualDescendants().OfType<GraphEditorView>().Single();
        view.Focus();
        await host.RunAsync("graphEditor.selectAll");

        await host.RunAsync("graphEditor.velocity");

        Assert.That(view.VelocityFlyout?.IsOpen, Is.True);
        Assert.That(view.IsKeyboardFocusWithin, Is.False);
        view.VelocityFlyout!.Hide();
    }

    [AvaloniaTest]
    public async Task The_selected_node_is_duplicated_renamed_and_deleted_from_the_palette()
    {
        await using Host host = await Host.OpenAsync("palette-nodes");
        var graph = new GraphModel();
        graph.Nodes.AddRange([new ExpressionNode { Position = { Value = (24, 24) } }, new OutputNode { Position = { Value = (320, 96) } }]);
        await TestShell.AddElementAsync(host.Editor, () => new NodeGraphDrawable { Model = { Value = graph } },
            MediaTime.Zero, MediaTime.FromSeconds(2));
        host.Editor.DockHost.OpenToolTabFromExtension(NodeGraphTabExtension.Instance, target: null);
        var tab = (NodeGraphTabViewModel)host.Editor.DockHost.FindToolContext(typeof(NodeGraphTabExtension))!;
        tab.Model.Value = graph;
        HeadlessTestHelpers.Render(3);
        Assert.That(host.Find("nodeGraph.delete").CanExecute(), Is.False, "nothing is selected");

        tab.NodeGraph.Value!.Nodes[0].IsSelected.Value = true;
        await host.RunAsync("nodeGraph.duplicate");
        Assert.That(graph.Nodes, Has.Count.EqualTo(3));

        await host.RunAsync("nodeGraph.rename");
        GraphNodeView node = host.View.GetVisualDescendants().OfType<GraphNodeView>()
            .Single(view => view.DataContext is GraphNodeViewModel { IsSelected.Value: true });
        Assert.That(FlyoutBase.GetAttachedFlyout(node), Is.Null);
        Assert.That(TopLevel.GetTopLevel(node)!.FocusManager!.GetFocusedElement(), Is.InstanceOf<TextBox>(), "the box for the name");
        host.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.None, null);
        HeadlessTestHelpers.Settle();

        await host.RunAsync("nodeGraph.delete");
        Assert.That(graph.Nodes, Has.Count.EqualTo(2));
    }

    [AvaloniaTest]
    public async Task Each_nudge_of_a_path_from_the_palette_is_one_step()
    {
        using var editor = await PathEditorInteractionTests.Fixture.Create();
        object target = ((ICommandTargetView)editor.View).CommandTarget;
        Assert.That(CanRun("nudgeRight"), Is.False, "nothing is selected");

        await RunAsync("selectAll");
        int before = editor.Editor.HistoryManager.UndoCount;
        await RunAsync("nudgeRight");
        await RunAsync("nudgeRight");
        Assert.That(editor.Editor.HistoryManager.UndoCount, Is.EqualTo(before + 2));

        Element element = editor.Editor.Scene.Children.Single();
        element.IsLocked.Value = true;
        Assert.That((CanRun("delete"), CanRun("nudgeRight"), CanRun("fitSelection")), Is.EqualTo((false, false, true)), "it is locked");
        element.IsLocked.Value = false;

        await RunAsync("delete");
        Assert.That(editor.Figure.Segments, Is.Empty);

        bool CanRun(string id) => Find(id).CanRun(target, new ContextCommandExecution(id));
        Task RunAsync(string id)
        {
            Assert.That(CanRun(id), Is.True, id);
            return Find(id).RunAsync(target, new ContextCommandExecution(id));
        }

        static ContextCommandDefinition Find(string id) => PathEditorInteraction.Commands.Single(command => command.Id == $"pathEditor.{id}");
    }

    private sealed class Host(Window window, MainView view, EditViewModel editor) : IAsyncDisposable
    {
        public Window Window => window;

        public MainView View => view;

        public EditViewModel Editor => editor;

        public static async Task<Host> OpenAsync(string name)
        {
            await TestReset.ResetShellAsync();
            EditViewModel editor = await TestShell.OpenNewSceneEditorAsync(name);
            var view = new MainView { DataContext = TestShell.MainViewModel };
            var window = new Window { Content = view, Width = 1200, Height = 800 };
            window.Show();
            HeadlessTestHelpers.Render(3);
            return new Host(window, view, editor);
        }

        public async Task<(GraphEditorTabViewModel Tab, KeyFrameAnimation<float> Animation)> OpenGraphAsync()
        {
            var animation = new KeyFrameAnimation<float>();
            foreach ((double time, float value) in new[] { (0d, 10f), (1d, 20f), (4d, 30f) })
                animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(time) }, Value = { Value = value } });
            var shape = new RectShape();
            ((IAnimatablePropertyAdapter<float>)PropertyAdapterFactory.CreateAdapter(shape.Width, shape)).Animation = animation;
            await TestShell.AddElementAsync(editor, () => shape, MediaTime.Zero, MediaTime.FromSeconds(5));
            editor.DockHost.OpenToolTabFromExtension(GraphEditorTabExtension.Instance, target: null);
            var tab = (GraphEditorTabViewModel)editor.DockHost.FindToolContext(typeof(GraphEditorTabExtension))!;
            tab.Element.Value = editor.Scene.Children.Single();
            tab.Select(animation);
            HeadlessTestHelpers.Render(3);
            return (tab, animation);
        }

        private IReadOnlyList<PaletteCommand> Commands()
        {
            MainViewModel main = TestShell.MainViewModel;
            return new CommandPaletteService(main.ContextCommandManager,
                new CommandPaletteHandlerProvider(() => main, main.EditorService), () => null, main.EditorService, main.ExtensionProvider)
                .EnumerateCommands();
        }

        public string[] ListedIds() => [.. Commands().Select(command => command.Id).Where(id => s_prefixes.Any(id.StartsWith))];

        public PaletteCommand Find(string id) => Commands().Single(command => command.Id == id);

        // Through the palette's own view, which moves the focus.
        public async Task RunAsync(string id)
        {
            CommandPaletteViewModel palette = TestShell.MainViewModel.CommandPalette;
            palette.Open();
            HeadlessTestHelpers.Settle();
            palette.Query.Value = Find(id).DisplayName;
            await HeadlessTestHelpers.WaitUntilAsync(() => palette.FilteredCommands.Any(item => item.Command.Id == id));
            palette.SelectedCommand.Value = palette.FilteredCommands.Single(item => item.Command.Id == id);
            await palette.ExecuteSelectedAsync();
            HeadlessTestHelpers.Render(3);
        }

        public async ValueTask DisposeAsync()
        {
            view.DataContext = null;
            window.Close();
            HeadlessTestHelpers.Settle();
            await TestReset.ResetShellAsync();
        }
    }
}
