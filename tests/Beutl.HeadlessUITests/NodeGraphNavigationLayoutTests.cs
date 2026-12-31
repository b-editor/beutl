using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.PanAndZoom;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Editor.Components.NodeGraphTab.ViewModels;
using Beutl.Editor.Components.NodeGraphTab.Views;
using Beutl.Editor.Services;
using Beutl.Language;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes.Group;
using Beutl.NodeGraph.Nodes.Utilities;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class NodeGraphNavigationLayoutTests
{
    [AvaloniaTest]
    public async Task Navigating_into_a_nested_group_keeps_each_breadcrumb_on_its_own_graph()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("node-navigation-nested");
        var graph = new GraphModel();
        var outer = new GroupNode();
        graph.Nodes.Add(outer);
        var inner = new GroupNode();
        outer.Group.Value.Nodes.Add(inner);
        using var model = new NodeGraphTabViewModel(editor);
        model.Model.Value = graph;

        model.NavigateTo(inner.Group.Value);

        Assert.That(model.Items.Select(item => item.NodeGraph), Is.EqualTo(new GraphModel[] { graph, outer.Group.Value, inner.Group.Value }));
        model.NavigateTo(1);
        Assert.That(model.NodeGraph.Value!.NodeGraph, Is.SameAs(outer.Group.Value));
    }

    // #6767: the label of the inner port hid the name that the user gave a port, on the group as well as inside it.
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task A_renamed_port_of_a_group_shows_its_name(bool inside)
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("node-port-name");
        var graph = new GraphModel();
        var drawable = new NodeGraphDrawable();
        drawable.Model.Value = graph;
        await TestShell.AddElementAsync(editor, () => drawable, MediaTime.Zero, MediaTime.FromSeconds(1));
        var group = new GroupNode { Position = { Value = (40, 20) } };
        graph.Nodes.Add(group);
        var input = new GroupInput { Position = { Value = (20, 20) } };
        var random = new RandomSingleNode { Position = { Value = (280, 20) } };
        group.Group.Value.Nodes.Add(input);
        group.Group.Value.Nodes.Add(random);
        input.AddNodePort(random.Maximum, out _);
        using var model = new NodeGraphTabViewModel(editor);
        model.Model.Value = graph;
        if (inside) model.NavigateTo(group.Group.Value);
        var view = new NodeGraphTabView { DataContext = model };
        var window = new Window { Content = view, Width = 560, Height = 300, RequestedThemeVariant = ThemeVariant.Dark };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            HeadlessCapture.SaveIfRequested(window, "GroupPortName", inside ? "inside" : "outside");
            editor.GetRequiredService<INodeGraphMutationService>().RenamePort((INodePort)input.Items.Single(), "Speed");
            HeadlessTestHelpers.Render(3);
            HeadlessCapture.SaveIfRequested(window, "GroupPortName", inside ? "inside-renamed" : "outside-renamed");

            GraphNodeView node = view.GetVisualDescendants().OfType<GraphNodeView>()
                .Single(item => item.DataContext is GraphNodeViewModel { GraphNode: var shown } && shown == (inside ? (GraphNode)input : group));
            Assert.That(node.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "Speed"), Is.True);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(320)]
    [TestCase(640)]
    public async Task Navigation_does_not_overlap_the_graph(int width)
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("node-navigation");
        var graph = new GraphModel();
        var drawable = new NodeGraphDrawable();
        drawable.Model.Value = graph;
        var element = new Element { Name = { Value = "Composition" } };
        element.AddObject(drawable);
        var group = new GroupNode { Position = { Value = (0, 0) } };
        graph.Nodes.Add(group);
        using var model = new NodeGraphTabViewModel(editor);
        model.Model.Value = graph;
        var view = new NodeGraphTabView { DataContext = model };
        var window = new Window
        {
            Content = view,
            Width = width,
            Height = 420,
            RequestedThemeVariant = ThemeVariant.Dark
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            NodeGraphView graphView = view.GetVisualDescendants().OfType<NodeGraphView>().Single();
            FABreadcrumbBar breadcrumb = view.GetVisualDescendants().OfType<FABreadcrumbBar>().Single();
            GraphNodeView node = graphView.GetVisualDescendants().OfType<GraphNodeView>().Single();
            Assert.That(node.GetVisualDescendants().OfType<TextBlock>().Any(x => x.Text == NodeGraphStrings.Group), Is.True);
            Assert.That(ToolTip.GetTip(node.FindControl<Border>("handle")!), Is.EqualTo(NodeGraphStrings.Group));
            string longNodeName = string.Concat(Enumerable.Repeat("Long node name ", 8));
            group.Name.Value = longNodeName;
            HeadlessTestHelpers.Render(3);
            Assert.That(ToolTip.GetTip(node.FindControl<Border>("handle")!), Is.EqualTo(longNodeName));
            group.Name.Value = "";
            HeadlessTestHelpers.Render(3);
            double breadcrumbBottom = breadcrumb.TranslatePoint(new Point(0, breadcrumb.Bounds.Height), view)!.Value.Y;
            double graphTop = graphView.TranslatePoint(default, view)!.Value.Y;
            double nodeTop = node.TranslatePoint(default, view)!.Value.Y;
            Assert.That(graphTop, Is.GreaterThanOrEqualTo(breadcrumbBottom));
            Assert.That(nodeTop, Is.GreaterThanOrEqualTo(breadcrumbBottom));

            Border navigation = view.FindControl<Border>("NavigationBar")!;
            ZoomBorder zoom = graphView.FindControl<ZoomBorder>("zoomBorder")!;
            zoom.EnableAnimations = false;
            double navigationHeight = navigation.Bounds.Height;
            Assert.That(graphTop, Is.EqualTo(navigation.Bounds.Bottom));

            // Moving a node still uses canvas coordinates after shifting the viewport down.
            Border handle = node.FindControl<Border>("handle")!;
            Point handlePoint = handle.TranslatePoint(new Point(95, 16), window)!.Value;
            Drag(handlePoint, new Vector(30, 20));
            Assert.That(group.Position.Value, Is.EqualTo((30d, 20d)));

            // Camera movement and zoom belong to the graph, not to the navigation band.
            Point emptyPoint = zoom.TranslatePoint(new Point(width - 40, 180), window)!.Value;
            Matrix beforePan = zoom.Matrix;
            Drag(emptyPoint, new Vector(-20, -10));
            Assert.That(zoom.Matrix, Is.Not.EqualTo(beforePan));
            Matrix beforeWheel = zoom.Matrix;
            window.MouseWheel(navigation.TranslatePoint(new Point(100, 10), window)!.Value, new Vector(0, 1));
            HeadlessTestHelpers.Render();
            Assert.That(zoom.Matrix, Is.EqualTo(beforeWheel));
            window.MouseWheel(emptyPoint, new Vector(0, 1));
            HeadlessTestHelpers.Render();
            Assert.That(zoom.Matrix.M11, Is.GreaterThan(beforeWheel.M11));
            zoom.Pan(0, -30, true);
            HeadlessTestHelpers.Render();
            Assert.That(navigation.Bounds.Height, Is.EqualTo(navigationHeight));

            zoom.SetMatrix(Matrix.Identity, true);
            HeadlessTestHelpers.Render();
            Button open = node.FindControl<Button>("openGroupButton")!;
            HeadlessTestHelpers.Click(open, move: true, ticks: 3);
            Assert.That(model.NodeGraph.Value!.NodeGraph, Is.SameAs(group.Group.Value));
            Assert.That(model.Items, Has.Count.EqualTo(2));
            FABreadcrumbBarItem parent = breadcrumb.GetVisualDescendants().OfType<FABreadcrumbBarItem>()
                .First(x => ReferenceEquals(x.Content, model.Items[0]));
            HeadlessTestHelpers.Click(parent, move: true, ticks: 3);
            Assert.That(model.NodeGraph.Value!.NodeGraph, Is.SameAs(graph));
            Assert.That(model.Items, Has.Count.EqualTo(1));

            element.Name.Value = string.Concat(Enumerable.Repeat("Long composition name ", 12));
            HeadlessTestHelpers.Render(3);
            Assert.That(navigation.Bounds.Height, Is.EqualTo(navigationHeight));
            TextBlock name = breadcrumb.GetVisualDescendants().OfType<TextBlock>().First(x => x.Text == element.Name.Value);
            Assert.That(ToolTip.GetTip(name), Is.EqualTo(element.Name.Value));
            Assert.That(name.Bounds.Width, Is.LessThanOrEqualTo(breadcrumb.Bounds.Width));
            Assert.That(breadcrumb.Bounds.Right, Is.LessThanOrEqualTo(navigation.Bounds.Width));

            model.Model.Value = null;
            HeadlessTestHelpers.Render(3);
            Assert.That(navigation.IsVisible, Is.False);
            Assert.That(graphView.TranslatePoint(default, view)!.Value.Y, Is.Zero);
            model.Model.Value = graph;
            window.Height = 180;
            HeadlessTestHelpers.Render(3);
            Assert.That(navigation.IsVisible, Is.True);
            Assert.That(graphView.Bounds.Height, Is.EqualTo(window.ClientSize.Height - navigation.Bounds.Height));

            void Drag(Point from, Vector delta)
            {
                Point to = from + delta;
                window.MouseMove(from);
                window.MouseDown(from, MouseButton.Left);
                window.MouseMove(to, RawInputModifiers.LeftMouseButton);
                window.MouseUp(to, MouseButton.Left);
                HeadlessTestHelpers.Render(3);
            }
        }
        finally
        {
            view.DataContext = null;
            window.Close();
        }
    }
}
