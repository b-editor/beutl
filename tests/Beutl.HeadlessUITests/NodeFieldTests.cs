using System.ComponentModel.DataAnnotations;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.PanAndZoom;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Collections;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.NodeGraphTab.ViewModels;
using Beutl.Editor.Components.NodeGraphTab.Views;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.PropertyEditors;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.NodeGraph.Nodes.Utilities;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using NUnit.Framework.Constraints;
using Matrix = Avalonia.Matrix;
using Point = Avalonia.Point;

namespace Beutl.HeadlessUITests;

// The inputs of a node look like the fields of the property panel, and offer what those do beside their ports.
[TestFixture]
public sealed class NodeFieldTests
{
    [AvaloniaTest]
    public async Task Every_name_of_a_node_starts_at_one_line()
    {
        var shadow = At(new FilterEffectNode<DropShadow>(), 260, 20);
        var puppet = At(new FilterEffectNode<Puppet>(), 500, 20);
        puppet.Object.Value.Pins.Add(new PuppetPin());
        var gradient = At(new FactoryNode<LinearGradientBrush>(), 740, 20);
        var script = At(new FilterEffectNode<CSharpScriptEffect>(), 1220, 20);
        script.Object.Value.Parameters.Add(new NumberScriptParameter { Name = { Value = "Radius" } });
        GraphNode[] nodes = [At(new TextNode(), 20, 20), shadow, puppet, gradient, At(new ExpressionNode(), 980, 20), script];
        await ShowAsync(nodes, async graph =>
        {
            // Numbers that stand apart have names too, and so has their unit.
            foreach (IInputPort numbers in new[] { InputOf(shadow, shadow.Object.Value.Position), InputOf(gradient, gradient.Object.Value.StartPoint) })
                ((PropertyEditorViewModel)((InputPortViewModel)graph.Row(numbers).DataContext!).PropertyEditorContext!).SeparateComponents();
            await FinishTransition();
            foreach (GraphNode node in nodes)
            {
                GraphNodeView view = graph.Node(node);
                double[] starts =
                [
                    .. view.GetVisualDescendants().OfType<NodePortView>()
                        .Where(row => row.IsEffectivelyVisible && row.DataContext is not OutputPortViewModel)
                        .Select(FindName).OfType<TextBlock>()
                        .Concat(view.GetVisualDescendants().OfType<TextBlock>().Where(text => text.Name is "PART_HeaderTextBlock" or "NumberText"
                            && text.IsEffectivelyVisible && !string.IsNullOrEmpty(text.Text)))
                        .Select(name => name.TranslatePoint(new Point(name.Padding.Left, 0), view)!.Value.X),
                ];
                Assert.That(starts, Is.Not.Empty.And.All.EqualTo(26).Within(0.01), node.GetType().Name);
            }
        }, width: 1480);
    }

    [AvaloniaTest]
    public async Task Names_without_a_field_stand_in_two_columns_while_they_fit()
    {
        var shadow = At(new FilterEffectNode<DropShadow>(), 20, 20);
        var measure = At(new MeasureNode(), 260, 20);
        await ShowAsync([shadow, measure], async graph =>
        {
            await FinishTransition();
            IInputPort input = shadow.Items.OfType<IInputPort>().First();
            double output = graph.HeightOf(OutputOf(shadow));
            Assert.Multiple(() =>
            {
                Assert.That(graph.HeightOf(input), Is.EqualTo(output).Within(0.01), "A wire from one effect to the next is straight.");
                Assert.That(new[] { measure.X, measure.Y, measure.Width, measure.Height }.Select(graph.HeightOf),
                    Is.EqualTo(Enumerable.Range(0, 4).Select(i => graph.HeightOf(measure.Input) + i * 24)).Within(0.01),
                    "The input is beside the first of the outputs.");
                foreach (INodeMember port in new INodeMember[] { input, OutputOf(shadow) })
                    Assert.That(graph.IsUnderPointer(port), Is.True, "Neither row covers the port of the other.");
            });

            double height = graph.Node(shadow).Bounds.Height;
            ((NodeMember)input).Display.Value = new DisplayAttribute { Name = new string('W', 40) };
            await FinishTransition();
            Assert.Multiple(() =>
            {
                Assert.That(graph.HeightOf(input), Is.EqualTo(output + 24).Within(0.01), "A name that needs the whole row has one.");
                Assert.That(graph.Node(shadow).Bounds.Height, Is.EqualTo(height + 24).Within(0.01));
            });
        });
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task A_wire_dropped_on_a_shared_row_takes_the_port_it_can_end_at(bool fromOutput)
    {
        var effect = At(new FilterEffectNode<DropShadow>(), 300, 20);
        var source = At(new FilterEffectInputNode(), 20, 20);
        var end = At(new OutputNode(), 20, 300);
        await ShowAsync([effect, source, end], async graph =>
        {
            await FinishTransition();
            IInputPort input = effect.Items.OfType<IInputPort>().First();
            // Over the name of the other port, at which the wire cannot end.
            NodePortView over = graph.Row(fromOutput ? OutputOf(effect) : input);
            graph.Drag(fromOutput ? source.Output : end.InputPort, HeadlessTestHelpers.Center(FindName(over)!, graph.Window));

            Connection connection = graph.Model.AllConnections.Single();
            Assert.Multiple(() =>
            {
                Assert.That(connection.Input.Value.Value, Is.SameAs(fromOutput ? input : end.InputPort));
                Assert.That(connection.Output.Value.Value, Is.SameAs(fromOutput ? source.Output : OutputOf(effect)));
            });
        });
    }

    [AvaloniaTest]
    public async Task Connecting_an_input_takes_only_its_value_away()
    {
        var rect = At(new RoundedRectGeometryNode(), 260, 20);
        var random = At(new RandomSingleNode(), 20, 20);
        await ShowAsync([rect, random], async graph =>
        {
            await FinishTransition();
            IInputPort width = InputOf(rect, rect.Object.Value.Width);
            (double Height, Point Name, double Port) Look()
                => (graph.Node(rect).Bounds.Height, FindName(graph.Row(width))!.TranslatePoint(default, graph.Node(rect))!.Value,
                    graph.HeightOf(width));
            var before = Look();
            Assert.That(graph.Row(width).GetVisualDescendants().OfType<PropertyEditor>(), Is.Not.Empty);

            graph.Model.Connect(width, random.Value);
            await FinishTransition();
            var connected = Look();
            Assert.Multiple(() =>
            {
                Assert.That(graph.Row(width).GetVisualDescendants().OfType<PropertyEditor>(), Is.Empty);
                Assert.That(connected.Height, Is.EqualTo(before.Height), "The rows below stay where they are.");
                Assert.That(connected.Name.X, Is.EqualTo(before.Name.X).Within(0.01));
                Assert.That(connected.Name.Y, Is.EqualTo(before.Name.Y).Within(1));
                Assert.That(connected.Port, Is.EqualTo(before.Port).Within(0.01));
            });
        });
    }

    // Its empty lines would leave a hole in the node.
    [AvaloniaTest]
    public async Task A_field_of_several_lines_shrinks_to_its_name_while_it_is_connected_and_the_wires_below_follow()
    {
        var text = At(new TextNode(), 260, 20);
        var random = At(new RandomSingleNode(), 20, 20);
        await ShowAsync([text, random], async graph =>
        {
            IInputPort content = InputOf(text, text.Object.Value.Text);
            IInputPort size = InputOf(text, text.Object.Value.Size);
            ConnectionViewModel WireOf(IInputPort input)
                => ((NodeGraphViewModel)graph.View.DataContext!).AllConnections.Single(wire => wire.Connection.Input.Value.Value == input);
            graph.Model.Connect(size, random.Value);
            await FinishTransition();
            double height = graph.Row(content).Bounds.Height;
            double end = WireOf(size).InputPortPosition.Value.Y;
            double port = graph.HeightOf(size);

            Connection connection = graph.Model.Connect(content, random.Value);
            await FinishTransition();
            Assert.Multiple(() =>
            {
                Assert.That(height, Is.GreaterThan(32));
                Assert.That(graph.Row(content).Bounds.Height, Is.EqualTo(32));
                Assert.That(FindName(graph.Row(content)), Is.Not.Null);
                Assert.That(graph.HeightOf(size), Is.EqualTo(port + 32 - height).Within(0.01));
                Assert.That(WireOf(size).InputPortPosition.Value.Y, Is.EqualTo(end + 32 - height).Within(0.01));
            });

            graph.Model.Disconnect(connection);
            await FinishTransition();
            Assert.That(graph.HeightOf(size), Is.EqualTo(port).Within(0.01));
        });
    }

    // As in the panel, the width of a box does nothing for a text that does not wrap. A wire always shows where it ends.
    [AvaloniaTest]
    public async Task An_input_without_effect_has_a_row_only_while_it_is_connected()
    {
        var text = At(new TextNode(), 260, 20);
        var random = At(new RandomSingleNode(), 20, 20);
        await ShowAsync([text, random], async graph =>
        {
            await FinishTransition();
            IInputPort width = InputOf(text, text.Object.Value.BoxWidth);
            double height = graph.Node(text).Bounds.Height;
            Assert.That(graph.Row(width).IsEffectivelyVisible, Is.False);

            Connection connection = graph.Model.Connect(width, random.Value);
            await FinishTransition();
            Assert.That(graph.Row(width).IsEffectivelyVisible, Is.True);
            Assert.That(graph.Node(text).Bounds.Height, Is.EqualTo(height + 36).Within(0.01), "A field and the gap above it");

            graph.Model.Disconnect(connection);
            await FinishTransition();
            Assert.That(graph.Row(width).IsEffectivelyVisible, Is.False);
            Assert.That(graph.Node(text).Bounds.Height, Is.EqualTo(height));
        });
    }

    // The graph gives the text what the wire brings, once it runs, so nothing says which numbers have an effect.
    [AvaloniaTest]
    public async Task The_numbers_of_the_box_of_a_text_keep_their_rows_while_a_wire_brings_its_wrapping()
    {
        var text = At(new TextNode(), 260, 20);
        text.Object.Value.Wrapping.Value = TextWrapping.Wrap;
        var inputs = At(new LayerInputNode(), 20, 20);
        var wrapping = new LayerInputNode.LayerInputPort<TextWrapping>();
        wrapping.SetupProperty("Wrapping");
        inputs.Items.Add(wrapping);
        await ShowAsync([text, inputs], async graph =>
        {
            await FinishTransition();
            NodePortView width = graph.Row(InputOf(text, text.Object.Value.BoxWidth));
            Assert.That(width.IsEffectivelyVisible, Is.True);

            graph.Model.Connect(InputOf(text, text.Object.Value.Wrapping), wrapping);
            await FinishTransition();
            Assert.That(width.IsEffectivelyVisible, Is.True);
        });
    }

    [AvaloniaTest]
    public async Task A_text_inside_a_node_leaves_out_what_has_no_effect_without_a_gap()
    {
        var text = new Beutl.Graphics.Shapes.TextBlock();
        await ShowDrawableAsync(text, async graph =>
        {
            AssertRows(Does.Contain(text.Wrapping).And.Not.Contain(text.BoxWidth).And.Not.Contain(text.MaxLines));

            text.Wrapping.Value = TextWrapping.Wrap;
            await FinishTransition();
            AssertRows(Does.Contain(text.BoxWidth).And.Not.Contain(text.MaxLines));

            void AssertRows(IResolveConstraint properties)
            {
                NodePortView[] rows = [.. graph.NestedRows];
                Assert.Multiple(() =>
                {
                    Assert.That(rows.Select(PropertyOf), properties);
                    Assert.That(
                        rows.Zip(rows.Skip(1), (above, below) => below.TranslatePoint(default, above)!.Value.Y - above.Bounds.Height),
                        Is.All.EqualTo(4).Within(0.01));
                });
            }
        });
    }

    // Of a list that starts without it, as the axes of a font do for one that has none.
    [AvaloniaTest]
    public void A_row_that_was_hidden_from_the_start_shows_once_its_field_does()
    {
        var field = new Border { Height = 32, IsVisible = false };
        var items = new ItemsControl
        {
            ItemsPanel = PropertyFieldsPanel.Template,
            ItemsSource = new[] { 0, 1 },
            ItemTemplate = new FuncDataTemplate<int>((i, _) => i == 0 ? new Border { Height = 32 } : field),
        };
        var window = new Window { Content = new StackPanel { Children = { items } }, Width = 240, Height = 200 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            Assert.That(items.Bounds.Height, Is.EqualTo(32), "No gap either");

            field.IsVisible = true;
            HeadlessTestHelpers.Render(3);
            Assert.That(items.Bounds.Height, Is.EqualTo(32 + 8 + 32));
        }
        finally
        {
            window.Close();
        }
    }

    // The panel shows them as one, in an editor that the page has for itself.
    [AvaloniaTest]
    public async Task The_width_and_the_height_of_a_page_inside_a_node_have_a_row_and_a_port_each()
    {
        var page = new HtmlClip { Sizing = { Value = DrawableSizing.Custom } };
        await ShowDrawableAsync(page, graph =>
        {
            Assert.That(graph.NestedRows.Select(PropertyOf).Take(4), Is.EqualTo(new IProperty[] { page.Source, page.Sizing, page.Width, page.Height }));
            return Task.CompletedTask;
        });
    }

    // The panel has all of them in sight, for which a node is too narrow. In both the picture goes back to its place.
    [AvaloniaTest]
    public async Task How_a_picture_fits_the_frame_is_chosen_from_a_list_in_a_node()
    {
        var move = new TranslateTransform(30, -20);
        var image = new SourceImage { Transform = { Value = new TransformGroup { Children = { move } } } };
        await ShowDrawableAsync(image, async graph =>
        {
            ComboBox list = graph.NestedRows.Single(row => PropertyOf(row) == image.FrameFit).GetVisualDescendants().OfType<EnumEditor>().Single()
                .GetVisualDescendants().OfType<ComboBox>().Single();
            list.SelectedIndex = Array.IndexOf(Enum.GetValues<FrameFit>(), FrameFit.Fill);
            await FinishTransition();
            Assert.That((image.FrameFit.Value, move.X.Value, move.Y.Value), Is.EqualTo((FrameFit.Fill, 0f, 0f)));
        });
    }

    [AvaloniaTest]
    [TestCase(1d)]
    [TestCase(0.6d)]
    public async Task A_drag_on_a_number_changes_it_and_leaves_the_node_where_it_is(double zoom)
    {
        using PointerLockScope pointer = PointerLockScope.Off(TestShell.Configuration.EditorConfig);
        var rect = At(new RoundedRectGeometryNode(), 40, 40);
        IExpressionProperty<float> height = rect.Object.Value.Height;
        height.Value = 100;
        await ShowAsync([rect], async graph =>
        {
            Beutl.Controls.ControlConfiguration.SetConfiguration(graph.Window, TestShell.Configuration);
            ZoomBorder border = graph.View.FindControl<ZoomBorder>("zoomBorder")!;
            border.EnableAnimations = false;
            border.SetMatrix(Matrix.CreateScale(zoom, zoom), true);
            await FinishTransition();
            NodePortView row = graph.Row(InputOf(rect, height));
            Point from = row.TranslatePoint(new Point(120, 16), graph.Window)!.Value;
            graph.Window.MouseMove(from);
            graph.Window.MouseDown(from, MouseButton.Left);
            for (int i = 1; i <= 5; i++) graph.Window.MouseMove(from + new Point(i * 8, 0), RawInputModifiers.LeftMouseButton);
            Assert.That(height.Value, Is.GreaterThan(100), "The value follows the pointer.");
            graph.Window.MouseUp(from + new Point(40, 0), MouseButton.Left);
            await FinishTransition();
            Assert.Multiple(() =>
            {
                Assert.That(height.Value, Is.GreaterThan(100));
                Assert.That(rect.Position.Value, Is.EqualTo((40d, 40d)));
                Assert.That(border.OffsetX, Is.Zero, "Nor does the graph move.");
            });
        });
    }

    [AvaloniaTest]
    public async Task The_diamond_of_a_number_adds_and_removes_keyframes()
    {
        var rect = At(new RoundedRectGeometryNode(), 20, 20);
        var random = At(new RandomSingleNode(), 260, 20);
        await ShowAsync([rect, random], async graph =>
        {
            await FinishTransition();
            // A property of what the node makes, and an input of the node itself.
            foreach (IInputPort port in new IInputPort[] { InputOf(rect, rect.Object.Value.Height), random.Maximum })
            {
                var property = (IAnimatablePropertyAdapter)port.Property!;
                Button diamond = graph.Row(port).GetVisualDescendants().OfType<PropertyEditorMenu>().Single().FindControl<Button>("menuButton")!;
                HeadlessTestHelpers.Click(diamond, move: true, ticks: 3);
                Assert.That(property.Animation?.KeyFrames, Has.Count.EqualTo(1), port.Name.Value);

                HeadlessTestHelpers.Click(diamond, move: true, ticks: 3);
                Assert.That(property.Animation?.KeyFrames.Count ?? 0, Is.Zero, port.Name.Value);
            }
        });
    }

    [AvaloniaTest]
    public async Task The_menu_offers_an_expression_only_where_the_input_can_have_one()
    {
        var rect = At(new RoundedRectGeometryNode(), 20, 20);
        var random = At(new RandomSingleNode(), 260, 20);
        await ShowAsync([rect, random], async graph =>
        {
            await FinishTransition();
            string?[] height = graph.OpenMenu(InputOf(rect, rect.Object.Value.Height));
            string?[] maximum = graph.OpenMenu(random.Maximum);
            string?[] fillType = graph.OpenMenu(InputOf(rect, rect.Object.Value.FillType));
            Assert.Multiple(() =>
            {
                Assert.That(height, Does.Contain("editExpressionItem").And.Contain("startMovementItem"));
                Assert.That(maximum, Does.Contain("startMovementItem").And.Not.Contain("editExpressionItem"),
                    "An input of the node itself takes other values through its port.");
                Assert.That(fillType[0], Is.EqualTo("editExpressionItem"), "No line above the first item of a property without keyframes.");
            });
        });
    }

    [AvaloniaTest]
    public async Task The_swatch_of_a_stroke_opens_the_window_of_its_brush()
    {
        var shape = At(new GeometryShapeNode(), 20, 20);
        await ShowAsync([shape], async graph =>
        {
            await FinishTransition();
            NodePortView row = graph.Row(shape.Pen);
            var stroke = (PenEditorViewModel)((InputPortViewModel)row.DataContext!).PropertyEditorContext!;
            stroke.IsExpanded.Value = true;
            await FinishTransition();
            Assert.That(shape.Pen.Property!.GetValue(), Is.Null, "A row that a saved state opens makes no stroke.");
            stroke.IsExpanded.Value = false;
            await FinishTransition();

            HeadlessTestHelpers.Click(row.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "swatchButton"), ticks: 3);
            await FinishTransition();
            Assert.Multiple(() =>
            {
                Assert.That(shape.Pen.Property!.GetValue(), Is.TypeOf<Pen>(), "A shape without a stroke gets one.");
                Assert.That(stroke.IsExpanded.Value, Is.True, "The brush is one of the rows below.");
                Assert.That(graph.Window.GetVisualDescendants().OfType<BrushEditorFlyoutPresenter>().Count(), Is.EqualTo(1));
            });
        }, width: 1000);
    }

    [AvaloniaTest]
    public async Task An_open_row_keeps_its_buttons_in_the_node_and_has_a_name_that_is_cut_off_in_its_tooltip()
    {
        var delay = At(new FilterEffectNode<DelayAnimationEffect>(), 20, 20);
        delay.Object.Value.Effect.Value = new FilterEffectGroup { Children = { new DisplacementMapEffect() } };
        await ShowAsync([delay], async graph =>
        {
            await FinishTransition();
            graph.Row(InputOf(delay, delay.Object.Value.Effect)).GetVisualDescendants().OfType<ToggleButton>()
                .Single(button => button.Name == "expandToggle").IsChecked = true;
            await FinishTransition();
            GraphNodeView node = graph.Node(delay);
            ObjectRow row = node.GetVisualDescendants().OfType<ObjectRow>().Single();
            ToggleButton heading = row.FindControl<ToggleButton>("reorderHandle")!;
            heading.IsChecked = true;
            await FinishTransition();

            string[] buttons = ["resetButton", "deleteButton", "visibilityButton"];
            double end = heading.TranslatePoint(new Point(heading.Bounds.Width, 0), node)!.Value.X;
            Assert.Multiple(() =>
            {
                Assert.That(buttons.Select(name => row.FindControl<Control>(name)!.IsEffectivelyVisible), Is.All.True);
                Assert.That(buttons.Select(name => row.FindControl<Control>(name)!.TranslatePoint(new Point(24, 0), node)!.Value.X),
                    Is.Ordered.And.All.LessThan(end));
                Assert.That(ToolTip.GetTip(heading), Does.StartWith(TypeDisplayHelpers.GetLocalizedName(typeof(DisplacementMapEffect))));
            });
        });
    }

    [AvaloniaTest]
    public async Task The_fields_below_a_gradient_are_those_of_the_selected_stop()
    {
        var gradient = At(new FactoryNode<LinearGradientBrush>(), 20, 20);
        ICoreList<GradientStop> stops = gradient.Object.Value.GradientStops;
        stops.AddRange([new GradientStop(Colors.Red, 0), new GradientStop(Colors.Blue, 0.5f), new GradientStop(Colors.Lime, 1)]);
        GradientStop blue = stops[1];
        await ShowAsync([gradient], async graph =>
        {
            await FinishTransition();
            GradientStopsEditor editor = graph.Node(gradient).GetVisualDescendants().OfType<GradientStopsEditor>().Single();
            var viewModel = (GradientStopsEditorViewModel)editor.DataContext!;
            IProperty?[] Shown() => [.. graph.NestedRows.Select(PropertyOf)];
            Assert.That(Shown(), Is.EqualTo(new IProperty[] { stops[0].Color, stops[0].Offset }));

            viewModel.SelectedItem.Value = viewModel.Stops.Value![1];
            await FinishTransition();
            Assert.That(Shown(), Is.EqualTo(new IProperty[] { blue.Color, blue.Offset }));

            // One that passes another changes places with it, and stays selected.
            new GradientStopPositionAdapter(stops, blue).SetValue(120);
            await FinishTransition();
            Assert.Multiple(() =>
            {
                Assert.That(stops.Select(stop => (stop.Color.Value, stop.Offset.Value)),
                    Is.EqualTo(new[] { (Colors.Red, 0f), (Colors.Blue, 1f), (Colors.Lime, 1f) }));
                Assert.That(Shown(), Is.EqualTo(new IProperty[] { blue.Color, blue.Offset }));
            });

            // As by an Undo of the first and a Redo.
            stops.Clear();
            await FinishTransition();
            Assert.That(Shown(), Is.Empty);
            stops.Add(blue);
            await FinishTransition();
            Assert.That(Shown(), Is.EqualTo(new IProperty[] { blue.Color, blue.Offset }));

            var name = editor.FindControl<TextBlock>("nameText")!;
            HeadlessTestHelpers.Click(name, button: MouseButton.Right, ticks: 3);
            var menu = (FAMenuFlyout)name.ContextFlyout!;
            Assert.Multiple(() =>
            {
                Assert.That(menu.IsOpen, Is.True);
                Assert.That(menu.Items.OfType<Control>().Where(item => item.IsVisible).Select(item => item.Name), Does.Contain("copyPropertyPathItem"));
            });
            menu.Hide();
        });
    }

    [AvaloniaTest]
    public async Task The_color_of_a_stop_has_the_control_that_an_extension_gives_for_nodes()
    {
        const int PackageId = -65640;
        TestShell.Extensions.AddExtensions(PackageId, [new ColorEditors()]);
        try
        {
            var gradient = At(new FactoryNode<LinearGradientBrush>(), 20, 20);
            var stop = new GradientStop(Colors.Red, 0);
            gradient.Object.Value.GradientStops.Add(stop);
            await ShowAsync([gradient], async graph =>
            {
                await FinishTransition();
                Assert.That(graph.NestedRows.Single(row => PropertyOf(row) == stop.Color).ProvidedEditor, Is.TypeOf<Border>());
            });
        }
        finally
        {
            _ = TestShell.Extensions.RemoveExtensions(PackageId);
        }
    }

    [Test]
    public void The_position_of_a_stop_is_a_percentage_that_keeps_the_stops_in_order()
    {
        GradientStop red = new(Colors.Red, 0.25f), blue = new(Colors.Blue, 0.5f), lime = new(Colors.Lime, 0.5f);
        ICoreList<GradientStop> stops = new LinearGradientBrush { GradientStops = { red, blue, lime } }.GradientStops;
        var position = new GradientStopPositionAdapter(stops, red);
        Assert.That(position.GetValue(), Is.EqualTo(25));

        position.SetValue(50);
        Assert.That(stops, Is.EqualTo(new[] { red, blue, lime }), "It reaches the others and does not pass them.");
        position.SetValue(75);
        Assert.That(stops, Is.EqualTo(new[] { blue, lime, red }));
        Assert.That(red.Offset.Value, Is.EqualTo(0.75f));
        position.SetValue(-10);
        Assert.That(stops, Is.EqualTo(new[] { red, blue, lime }));
        Assert.That(red.Offset.Value, Is.Zero);
    }

    private static T At<T>(T node, double x, double y)
        where T : GraphNode
    {
        node.Position.Value = (x, y);
        return node;
    }

    private static IInputPort InputOf(GraphNode node, IProperty property)
        => node.Items.OfType<IInputPort>().Single(port => ReferenceEquals(port.Property?.GetEngineProperty(), property));

    private static IOutputPort OutputOf(GraphNode node) => node.Items.OfType<IOutputPort>().Single();

    private static IProperty? PropertyOf(NodePortView row) => ((NodePortViewModel)row.DataContext!).Model!.Property!.GetEngineProperty();

    // What shows the name of a port, or null for a row that shows its value alone.
    private static TextBlock? FindName(NodePortView row)
    {
        string name = ((NodeMemberViewModel)row.DataContext!).Name.Value;
        return row.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(text => text.Text == name && text.IsEffectivelyVisible);
    }

    private static async Task FinishTransition()
    {
        HeadlessTestHelpers.Render(3);
        await Task.Delay(300);
        HeadlessTestHelpers.Render(3);
    }

    // Shows a brush that draws drawable, with the rows of that open.
    private static Task ShowDrawableAsync(Drawable drawable, Func<ShownGraph, Task> act)
    {
        var brush = At(new FactoryNode<DrawableBrush>(), 20, 20);
        brush.Object.Value.Drawable.Value = drawable;
        return ShowAsync([brush], async graph =>
        {
            await FinishTransition();
            graph.Row(InputOf(brush, brush.Object.Value.Drawable)).GetVisualDescendants().OfType<ToggleButton>()
                .Single(button => button.Name == "expandToggle").IsChecked = true;
            await FinishTransition();
            await act(graph);
        });
    }

    private static async Task ShowAsync(GraphNode[] nodes, Func<ShownGraph, Task> act, double width = 640, double height = 900)
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("node-fields");
        var graph = new GraphModel();
        graph.Nodes.AddRange(nodes);
        using var viewModel = new NodeGraphViewModel(graph, editor);
        var view = new NodeGraphView { DataContext = viewModel };
        var window = new Window { Content = view, Width = width, Height = height };
        try
        {
            window.Show();
            await act(new ShownGraph(graph, view, window));
        }
        finally
        {
            view.DataContext = null;
            window.Close();
        }
    }

    private sealed class ColorEditors : PropertyEditorExtension
    {
        protected internal override void RegisterEditors(PropertyEditorRegistry registry)
            => registry.Register<Color, ValueEditorViewModel<Color>>(
                property => new(property), _ => new TextBlock(), new PropertyEditorOptions { CreateNodeControl = _ => new Border() });
    }

    private sealed record ShownGraph(GraphModel Model, NodeGraphView View, Window Window)
    {
        public GraphNodeView Node(GraphNode node)
            => View.GetVisualDescendants().OfType<GraphNodeView>().Single(view => ((GraphNodeViewModel)view.DataContext!).GraphNode == node);

        public NodePortView Row(INodeMember port)
            => View.GetVisualDescendants().OfType<NodePortView>().Single(row => ((NodeMemberViewModel)row.DataContext!).Model == port);

        // What the objects in inputs have.
        public IEnumerable<NodePortView> NestedRows
            => View.GetVisualDescendants().OfType<NodePortView>().Where(row => row is { ProvidedEditor: not null, IsEffectivelyVisible: true });

        public bool IsUnderPointer(INodeMember port)
            => ReferenceEquals(Window.InputHitTest(HeadlessTestHelpers.Center(PointOf(port), Window)), PointOf(port));

        // Of the middle of the port, from the top of the graph.
        public double HeightOf(INodeMember port) => PointOf(port).TranslatePoint(new Point(5, 5), View)!.Value.Y;

        public void Drag(INodeMember port, Point to)
        {
            Point from = HeadlessTestHelpers.Center(PointOf(port), Window);
            Window.MouseMove(from);
            Window.MouseDown(from, MouseButton.Left);
            Window.MouseMove(to, RawInputModifiers.LeftMouseButton);
            Window.MouseUp(to, MouseButton.Left);
            HeadlessTestHelpers.Render(3);
        }

        // The names of the items that a right click on the field of an input shows, or null for a line.
        public string?[] OpenMenu(IInputPort port)
        {
            FAMenuFlyout flyout = PropertyEditorTestHost.OpenFieldMenu(Row(port));
            string?[] items = [.. flyout.Items.OfType<Control>().Where(item => item.IsVisible).Select(item => item is FAMenuFlyoutSeparator ? null : item.Name)];
            flyout.Hide();
            HeadlessTestHelpers.Render(3);
            return items;
        }

        private NodePortPoint PointOf(INodeMember port)
            => View.GetVisualDescendants().OfType<NodePortPoint>().Single(point => (point.DataContext as NodePortViewModel)?.Model == port);
    }
}
