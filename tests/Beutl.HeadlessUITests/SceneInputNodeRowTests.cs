using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.NodeGraphTab.ViewModels;
using Beutl.Editor.Components.NodeGraphTab.Views;
using Beutl.Editor.Components.SceneInputs.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using TextBlock = Beutl.Graphics.Shapes.TextBlock;

namespace Beutl.HeadlessUITests;

// The fields of nodes that the inputs of scenes come to.
[TestFixture]
[NonParallelizable]
public sealed class SceneInputNodeRowTests
{
    [AvaloniaTest]
    public async Task The_menu_of_a_field_connects_it_to_an_input_through_a_node_that_it_adds()
    {
        using Host host = await Host.OpenAsync();
        SceneInput width = AddInput(host.Scene, "Band width", 620);
        AddInput(host.Scene, "Title", new TextBlock(), nameof(TextBlock.Text));
        var rect = new RectGeometryNode();
        host.Add(rect);

        FAMenuFlyoutSubItem menu = host.OpenLinkMenu(rect, "Width");
        FAMenuFlyoutItem[] items = [.. menu.Items.OfType<FAMenuFlyoutItem>()];
        Assert.That(items.Select(item => item.Text), Is.EqualTo(new[] { "Band width", Language.Strings.NewSceneInput }), "Only what the field can take.");
        Invoke(items[0]);

        Assert.Multiple(() =>
        {
            Assert.That(host.Labels<SceneInputsNode>(), Is.EqualTo(new[] { "Band width", "Title" }));
            Assert.That(SceneInputOperations.FindWires(host.Scene, width), Has.Count.EqualTo(1));
        });
        host.Editor.HistoryManager.Undo();
        Assert.That(host.Graph.Nodes, Is.EqualTo(new GraphNode[] { rect }), "One step takes the node and the wire back.");

        Invoke(host.OpenLinkMenu(rect, "Height").Items.OfType<FAMenuFlyoutItem>().Last());
        Assert.That(host.Scene.Inputs.Select(input => input.Name.Value), Has.Member("Height"));
    }

    [AvaloniaTest]
    public async Task A_node_that_draws_a_scene_has_its_own_values_for_the_inputs_of_the_pictures()
    {
        using Host host = await Host.OpenAsync();
        var card = new Scene(1280, 720, "card")
        {
            Uri = new Uri(Path.Combine(Path.GetDirectoryName(host.Project.Uri!.LocalPath)!, $"{Guid.NewGuid():N}.scene"))
        };
        SceneInput width = AddInput(card, "Band width", 620);
        SceneInput volume = AddInput(card, "Volume", new Beutl.Audio.SourceSound(), nameof(Beutl.Audio.Sound.Gain));
        var sound = new Beutl.Audio.SourceSound();
        var element = new Element { Length = { Value = MediaTime.FromSeconds(1) }, Uri = new Uri(card.Uri, $"{Guid.NewGuid():N}.belm") };
        element.AddObject(sound);
        card.Children.Add(element);
        SceneInputOperations.Link(volume, [sound.Gain]);
        host.Project.Items.Add(card);

        var node = new SceneNode();
        node.Object.Value.ReferencedScene.Expression = Expression.CreateReference<Scene?>(card.Id.Value);
        host.Add(node);
        Assert.That(host.VisibleRows().Select(row => row.Name.Value), Is.EqualTo(new[] { "Band width" }), "Not what only the sound uses.");

        PlacedSceneInputPortViewModel Row() => host.VisibleRows().Single();
        ((IProperty<float>)Row().Input.Properties[0]).Value = 300;
        host.Editor.HistoryManager.Commit("Edit");
        HeadlessTestHelpers.Render(3);
        Assert.Multiple(() =>
        {
            Assert.That(Row().Input.IsChanged.Value, Is.True);
            Assert.That(node.InputValues.Single().GetValueProperties().Single().Value, Is.EqualTo(300));
            Assert.That(width.GetValueProperties().Single().Value, Is.EqualTo(620), "The scene keeps its value.");
        });

        Row().Input.Revert();
        HeadlessTestHelpers.Render(3);
        Assert.That((node.InputValues.Count, Row().Input.IsChanged.Value), Is.EqualTo((0, false)));
        host.Editor.HistoryManager.Undo();
        HeadlessTestHelpers.Render(3);
        Assert.That(((IProperty<float>)Row().Input.Properties[0]).Value, Is.EqualTo(300));
    }

    [AvaloniaTest]
    public async Task The_connections_of_an_input_name_the_fields_that_its_wires_lead_to()
    {
        using Host host = await Host.OpenAsync();
        SceneInput width = AddInput(host.Scene, "Band width", 620);
        var rect = new RectGeometryNode();
        host.Add(rect);
        SceneInputOperations.Connect(Port(rect, "Width"), width.GetValueProperties()[0]);

        using var connections = new SceneInputConnectionsViewModel(host.Editor, host.Scene, width);
        Assert.That(connections.Entries.Single().PropertyPath, Is.EqualTo("Rectangle › Width"));
        connections.Entries.Single().Reveal();
        HeadlessTestHelpers.Render(5);
        Assert.That(host.Editor.FindToolTab<NodeGraphTabViewModel>()!.NodeGraph.Value!.Nodes.Single(node => node.IsSelected.Value).GraphNode,
            Is.SameAs(rect));

        connections.Entries.Single().Unlink();
        Assert.Multiple(() =>
        {
            Assert.That(connections.Entries, Is.Empty);
            Assert.That(rect.Object.Value.Width.Value, Is.EqualTo(620), "The field keeps what the input gave.");
        });
    }

    // As when an agent writes the input anew: the port and its wires stay, and the field edits the new value.
    [AvaloniaTest]
    public async Task A_field_follows_the_value_of_an_input_that_is_replaced()
    {
        using Host host = await Host.OpenAsync();
        SceneInput width = AddInput(host.Scene, "Band width", 620);
        host.Add(new SceneInputsNode());
        INodeMember port = host.Rows<SceneInputsNode>().Single().Model!;

        width.Holder.Value = new RectShape { Id = { Value = width.Holder.Value!.Id.Value }, Width = { Value = 99 } };
        HeadlessTestHelpers.Render(3);

        NodeMemberViewModel row = host.Rows<SceneInputsNode>().Single();
        Assert.That(row.Model, Is.SameAs(port));
        Assert.That(((PropertyEditorViewModel)row.PropertyEditorContext!).PropertyAdapter.GetValue(), Is.EqualTo(99));
    }

    private static IInputPort Port(GraphNode node, string name) => node.Items.OfType<IInputPort>().Single(port => port.Name.Value == name);

    private static void Invoke(FAMenuFlyoutItem item)
    {
        item.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        HeadlessTestHelpers.Render(3);
    }

    [AvaloniaTest]
    public async Task An_input_shows_whatever_its_value_is_used_with()
    {
        using Host host = await Host.OpenAsync();
        var card = new Scene(1280, 720, "card")
        {
            Uri = new Uri(Path.Combine(Path.GetDirectoryName(host.Project.Uri!.LocalPath)!, $"{Guid.NewGuid():N}.scene"))
        };
        // The scene has a bokeh with corners. What holds the input's value is one of its own, a round one.
        AddInput(card, "Sides", new Bokeh(), nameof(Bokeh.Sides));
        host.Project.Items.Add(card);

        var node = new SceneNode();
        node.Object.Value.ReferencedScene.Expression = Expression.CreateReference<Scene?>(card.Id.Value);
        host.Add(node);
        Assert.That(host.VisibleRows().Select(row => row.Name.Value), Is.EqualTo(new[] { "Sides" }));
    }

    private static SceneInput AddInput(Scene scene, string name, float width)
        => AddInput(scene, name, new RectShape { Width = { Value = width } }, nameof(RectShape.Width));

    private static SceneInput AddInput(Scene scene, string name, EngineObject holder, string propertyName)
    {
        var input = new SceneInput { Name = { Value = name } };
        input.PropertyNames.Add(propertyName);
        input.Holder.Value = holder;
        scene.Inputs.Add(input);
        return input;
    }

    private sealed class Host : IDisposable
    {
        private readonly NodeGraphViewModel _viewModel;
        private readonly NodeGraphView _view;
        private readonly Window _window;

        private Host(Project project, EditViewModel editor, GraphModel graph)
        {
            Project = project;
            Editor = editor;
            Graph = graph;
            _viewModel = new NodeGraphViewModel(graph, editor);
            _view = new NodeGraphView { DataContext = _viewModel };
            _window = new Window { Content = _view, Width = 900, Height = 600 };
            _window.Show();
        }

        public Project Project { get; }

        public EditViewModel Editor { get; }

        public Scene Scene => Editor.Scene;

        public GraphModel Graph { get; }

        public static async Task<Host> OpenAsync()
        {
            (Project project, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("inputs", duration: MediaTime.FromSeconds(5));
            var drawable = new NodeGraphDrawable();
            await TestShell.AddElementAsync(editor, () => drawable, MediaTime.Zero, MediaTime.FromSeconds(5));
            drawable.FindHierarchicalParent<Element>()!.Name.Value = "";
            GraphModel graph = drawable.Model.Value!;
            graph.Nodes.Clear();
            return new Host(project, editor, graph);
        }

        public void Add(GraphNode node)
        {
            node.Position.Value = (320, 20);
            Graph.Nodes.Add(node);
            Editor.HistoryManager.Commit("Setup");
            HeadlessTestHelpers.Render(5);
        }

        public string[] Labels<T>()
            => [.. Rows<T>().Select(item => item.Name.Value)];

        public IReadOnlyList<NodeMemberViewModel> Rows<T>() => _viewModel.Nodes.Single(node => node.GraphNode is T).Items;

        public PlacedSceneInputPortViewModel[] VisibleRows()
            => [.. _view.GetVisualDescendants().OfType<NodePortView>().Where(row => row.IsVisible)
                .Select(row => row.DataContext).OfType<PlacedSceneInputPortViewModel>()];

        public FAMenuFlyoutSubItem OpenLinkMenu(GraphNode node, string port)
        {
            NodePortView row = _view.GetVisualDescendants().OfType<NodePortView>()
                .Single(row => (row.DataContext as NodeMemberViewModel)?.Model == Port(node, port));
            FAMenuFlyout menu = PropertyEditorTestHost.OpenFieldMenu(row);
            var item = menu.Items.OfType<FAMenuFlyoutSubItem>().Single(item => item.Name == "linkToSceneInputMenu");
            Assert.That(item.IsVisible, Is.True);
            menu.Hide();
            return item;
        }

        public void Dispose()
        {
            _window.Close();
            _view.DataContext = null;
            _viewModel.Dispose();
        }
    }
}
