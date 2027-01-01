using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.PanAndZoom;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Api.Services;
using Beutl.Editor;
using Beutl.Editor.Components;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.NodeGraphTab;
using Beutl.Editor.Components.NodeGraphTab.ViewModels;
using Beutl.Editor.Components.NodeGraphTab.Views;
using Beutl.Editor.Components.Services;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.NodeGraph.Nodes.Utilities;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class NodeGraphInputTests
{
    [AvaloniaTest]
    public async Task Node_deletion_uses_the_configured_key_from_the_node_header()
    {
        using GraphSession session = await GraphSession.CreateAsync();
        var manager = new ContextCommandManager(new ContextCommandSettingsStore([], persist: false), new NotificationService());
        manager.Register(NodeGraphTabExtension.Instance);
        var entry = manager.GetDefinitions<NodeGraphTabExtension>().Single(IsDelete);
        manager.ChangeKeyGesture(entry, new KeyGesture(Key.F8), ContextCommandManager.CurrentPlatform);
        var previous = AppHelper.GetContextCommandManager;
        AppHelper.GetContextCommandManager = () => manager;
        try
        {
            GraphNodeView node = session.Canvas.Children.OfType<GraphNodeView>()
                .Single(view => view.DataContext is GraphNodeViewModel { GraphNode: ExpressionNode });
            Assert.That(node.FindControl<Border>("handle")!.Focus(), Is.True);
            session.PressKey(Key.Delete);
            Assert.That(session.Model.Nodes, Has.Count.EqualTo(2));
            Assert.That(session.PressKey(Key.F8).Handled, Is.True);
            Assert.That(session.Model.Nodes.Single().GraphNode, Is.TypeOf<OutputNode>());
        }
        finally
        {
            AppHelper.GetContextCommandManager = previous;
        }
    }

    [AvaloniaTest]
    public void The_macOS_keymap_keeps_Delete_and_adds_Backspace()
    {
        var manager = new ContextCommandManager(new ContextCommandSettingsStore([], persist: false), new NotificationService());
        manager.Register(NodeGraphTabExtension.Instance);
        ContextCommandEntry entry = manager.GetDefinitions<NodeGraphTabExtension>().Single(IsDelete);

        Assert.That(entry.KeyGestures.Where(gesture => gesture.Platform == OSPlatform.OSX).Select(gesture => gesture.KeyGesture?.Key),
            Is.EqualTo(new[] { Key.Delete, Key.Back }));
        Assert.That(entry.KeyGestures.Where(gesture => gesture.Platform == OSPlatform.Windows).Select(gesture => gesture.KeyGesture?.Key),
            Is.EqualTo(new[] { Key.Delete }));
    }

    [AvaloniaTest]
    [TestCase(Key.Delete)]
    [TestCase(Key.Back)]
    public async Task Delete_and_backspace_remove_the_selection_as_one_undo_step(Key key)
    {
        using GraphSession session = await GraphSession.CreateAsync(attachToScene: true);
        var history = ((EditViewModel)session.Model.EditorContext).HistoryManager;
        int before = history.UndoCount;
        foreach (GraphNodeViewModel node in session.Model.Nodes) node.IsSelected.Value = true;

        var previous = AppHelper.GetContextCommandManager;
        ContextCommandManager keymap = CreateDeleteKeymap();
        AppHelper.GetContextCommandManager = () => keymap;
        try
        {
            Assert.That(session.Zoom.Focus(), Is.True);
            Assert.That(session.PressKey(key).Handled, Is.True);
            Assert.That(session.Model.Nodes, Is.Empty);
            Assert.That(history.UndoCount, Is.EqualTo(before + 1));
            Assert.That(history.Undo(), Is.True);
            Assert.That(session.Model.Nodes, Has.Count.EqualTo(2));
            Assert.That(session.Model.AllConnections, Has.Count.EqualTo(1));
        }
        finally
        {
            AppHelper.GetContextCommandManager = previous;
        }
    }

    [AvaloniaTest]
    [TestCase(Key.Delete, "13")]
    [TestCase(Key.Back, "23")]
    public async Task Delete_and_backspace_edit_text_when_a_node_input_has_focus(Key key, string expectedText)
    {
        using GraphSession session = await GraphSession.CreateAsync();
        foreach (GraphNodeViewModel node in session.Model.Nodes) node.IsSelected.Value = true;
        TextBox input = session.View.GetVisualDescendants().OfType<TextBox>().Single();
        Assert.That(input.Focus(), Is.True);
        input.Text = "123";
        input.CaretIndex = 1;

        var previous = AppHelper.GetContextCommandManager;
        ContextCommandManager keymap = CreateDeleteKeymap();
        AppHelper.GetContextCommandManager = () => keymap;
        try
        {
            session.PressKey(key);
            Assert.Multiple(() =>
            {
                Assert.That(input.Text, Is.EqualTo(expectedText));
                Assert.That(session.Model.Nodes, Has.Count.EqualTo(2));
            });
        }
        finally
        {
            AppHelper.GetContextCommandManager = previous;
        }
    }

    private static bool IsDelete(ContextCommandEntry entry) => entry.Definition.Id == NodeGraphTabExtension.DeleteCommandId;

    [AvaloniaTest]
    public async Task F_brings_all_nodes_into_view_and_Shift_F_the_selected_ones()
    {
        using GraphSession session = await GraphSession.CreateAsync();
        session.Model.Nodes[1].Position.Value = new Point(2400, 1600);
        HeadlessTestHelpers.Render(3);
        Assert.That(session.Zoom.Focus(), Is.True);

        Assert.That(session.PressKey(Key.F).Handled, Is.True);
        HeadlessTestHelpers.Render(2);
        Assert.Multiple(() =>
        {
            Assert.That(session.NodesInView(), Is.EqualTo(new[] { true, true }));
            Assert.That(session.Zoom.ZoomX, Is.LessThan(1));
            Assert.That(session.Model.Matrix.Value, Is.EqualTo(session.Zoom.Matrix), "The tab keeps the view.");
        });

        Matrix all = session.Zoom.Matrix;
        Assert.That(session.PressKey(Key.F, RawInputModifiers.Shift).Handled, Is.False, "Nothing is selected.");
        Assert.That(session.Zoom.Matrix, Is.EqualTo(all));
        session.Model.Nodes[1].IsSelected.Value = true;
        session.PressKey(Key.F, RawInputModifiers.Shift);
        HeadlessTestHelpers.Render(2);
        Assert.Multiple(() =>
        {
            Assert.That(session.NodesInView(), Is.EqualTo(new[] { false, true }));
            Assert.That(session.Zoom.ZoomX, Is.EqualTo(1), "One node is not enlarged.");
        });
    }

    [AvaloniaTest]
    public async Task F2_renames_the_focused_or_the_only_selected_node()
    {
        using GraphSession session = await GraphSession.CreateAsync(attachToScene: true);
        GraphNodeView[] views = [.. session.Model.Nodes.Select(node => session.Canvas.Children.OfType<GraphNodeView>().Single(view => view.DataContext == node))];
        foreach (GraphNodeViewModel node in session.Model.Nodes) node.IsSelected.Value = true;
        Assert.That(session.Zoom.Focus(), Is.True);
        Assert.That(session.PressKey(Key.F2).Handled, Is.False, "Two are selected.");

        session.Model.Nodes[0].IsSelected.Value = false;
        Rename("Result");
        Assert.That(session.Model.Nodes[1].GraphNode.Name.Value, Is.EqualTo("Result"));

        Assert.That(views[0].FindControl<Border>("handle")!.Focus(), Is.True);
        Rename("Speed");
        Assert.That(session.Model.Nodes.Select(node => node.GraphNode.Name.Value), Is.EqualTo(new[] { "Speed", "Result" }));

        void Rename(string name)
        {
            Assert.That(session.PressKey(Key.F2).Handled, Is.True);
            HeadlessTestHelpers.Render(2);
            var box = (TextBox)session.Window.FocusManager!.GetFocusedElement()!;
            box.Text = name;
            session.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            HeadlessTestHelpers.Render(2);
        }
    }

    [AvaloniaTest]
    public async Task Copied_nodes_are_pasted_beside_the_originals_with_their_connection()
    {
        using GraphSession session = await GraphSession.CreateAsync(attachToScene: true);
        HistoryManager history = ((EditViewModel)session.Model.EditorContext).HistoryManager;
        foreach (GraphNodeViewModel node in session.Model.Nodes) node.IsSelected.Value = true;
        Assert.That(session.Zoom.Focus(), Is.True);
        int before = history.UndoCount;

        Assert.That(session.PressKey(Key.C, CommandKey).Handled, Is.True);
        Assert.That(history.UndoCount, Is.EqualTo(before), "Copying is no edit.");
        await Paste(4);
        await Paste(6);
        Assert.Multiple(() =>
        {
            Assert.That(Positions(), Is.EqualTo(new[] { (24, 24), (320, 96), (48, 48), (344, 120), (72, 72), (368, 144) }));
            Assert.That(session.Model.AllConnections, Has.Count.EqualTo(3));
            Assert.That(session.Model.Nodes.Select(node => node.IsSelected.Value), Is.EqualTo(new[] { false, false, false, false, true, true }));
            Assert.That(history.UndoCount, Is.EqualTo(before + 2));
        });
        HeadlessCapture.SaveIfRequested(session.Window, nameof(NodeGraphInputTests), "pasted");

        Assert.That(session.PressKey(Key.X, CommandKey).Handled, Is.True);
        await HeadlessTestHelpers.WaitUntilAsync(() => session.Model.Nodes.Count == 4);
        Assert.That(history.UndoCount, Is.EqualTo(before + 3));
        await Paste(6);
        Assert.That(Positions()[4..], Is.EqualTo(new[] { (72, 72), (368, 144) }), "Nothing is where they were cut.");

        history.Undo();
        history.Undo();
        history.Undo();
        history.Undo();
        Assert.That((session.Model.Nodes.Count, session.Model.AllConnections.Count), Is.EqualTo((2, 1)));

        async Task Paste(int expected)
        {
            Assert.That(session.PressKey(Key.V, CommandKey).Handled, Is.True);
            await HeadlessTestHelpers.WaitUntilAsync(() => session.Model.Nodes.Count == expected);
            HeadlessTestHelpers.Render(2);
        }

        (int, int)[] Positions() => [.. session.Model.Nodes.Select(node => ((int)node.Position.Value.X, (int)node.Position.Value.Y))];
    }

    [AvaloniaTest]
    public async Task Duplicate_takes_the_focused_node_and_leaves_the_clipboard_alone()
    {
        using GraphSession session = await GraphSession.CreateAsync(attachToScene: true);
        var clipboard = TopLevel.GetTopLevel(session.View)!.Clipboard!;
        await clipboard.SetTextAsync("kept");
        GraphNodeView view = session.Canvas.Children.OfType<GraphNodeView>().Single(item => item.DataContext == session.Model.Nodes[0]);
        Assert.That(view.FindControl<Border>("handle")!.Focus(), Is.True);

        Assert.That(session.PressKey(Key.D, CommandKey).Handled, Is.True);

        var copy = (ExpressionNode)session.Model.Nodes[2].GraphNode;
        Assert.Multiple(() =>
        {
            Assert.That(session.Model.Nodes, Has.Count.EqualTo(3));
            Assert.That(copy.Expression.Property!.GetValue(), Is.EqualTo("1"));
            Assert.That(session.Model.AllConnections, Has.Count.EqualTo(1), "The one to the output node is not copied.");
        });
        Assert.That(await clipboard.TryGetTextAsync(), Is.EqualTo("kept"));
    }

    [AvaloniaTest]
    public async Task Copied_nodes_go_into_another_graph_where_its_menu_was_opened_or_where_it_shows()
    {
        using GraphSession from = await GraphSession.CreateAsync(attachToScene: true);
        var clipboard = TopLevel.GetTopLevel(from.View)!.Clipboard!;
        Assert.That(await from.Model.CopyNodesAsync([from.Model.Nodes[0]], new AvaloniaClipboardGateway(clipboard)), Is.True);
        string json = (await clipboard.TryGetValueAsync(BeutlDataFormats.GraphNodes))!;
        using GraphSession session = await GraphSession.CreateAsync(attachToScene: true);
        await TopLevel.GetTopLevel(session.View)!.Clipboard!.SetValueAsync(BeutlDataFormats.GraphNodes, json);

        var point = new Point(300, 250);
        session.Window.MouseDown(point, MouseButton.Right);
        session.Window.MouseUp(point, MouseButton.Right);
        var menu = (FAMenuFlyout)session.Zoom.ContextFlyout!;
        FAMenuFlyoutItem paste = menu.Items.OfType<FAMenuFlyoutItem>().Single(item => item.Text == Strings.Paste);
        await HeadlessTestHelpers.WaitUntilAsync(() => paste.IsEnabled);
        HeadlessTestHelpers.Render(2);
        HeadlessCapture.SaveIfRequested(menu.Popup.Child!, nameof(NodeGraphInputTests), "graph-menu-paste");
        HeadlessTestHelpers.Click(paste, move: true);
        await HeadlessTestHelpers.WaitUntilAsync(() => session.Model.Nodes.Count == 3);
        session.AssertRenderedPoint(session.Model.Nodes[2].Position.Value, point);

        // Far from where the node was copied.
        session.Zoom.SetMatrix(Matrix.CreateTranslation(-5000, -5000), true);
        Assert.That(session.Zoom.Focus(), Is.True);
        session.PressKey(Key.V, CommandKey);
        await HeadlessTestHelpers.WaitUntilAsync(() => session.Model.Nodes.Count == 4);
        HeadlessTestHelpers.Render(3);
        Assert.That(session.NodesInView(), Is.EqualTo(new[] { false, false, false, true }));
    }

    [AvaloniaTest]
    public async Task The_menu_of_a_node_acts_on_all_selected_nodes()
    {
        using GraphSession session = await GraphSession.CreateAsync(attachToScene: true);
        GraphNodeView view = session.Canvas.Children.OfType<GraphNodeView>().Single(item => item.DataContext == session.Model.Nodes[0]);
        var handle = view.FindControl<Border>("handle")!;
        var menu = (FAMenuFlyout)handle.ContextFlyout!;

        Choose(Strings.Duplicate);
        Assert.That(session.Model.Nodes, Has.Count.EqualTo(3), "Only this one while it is not selected.");
        session.Model.Nodes[0].IsSelected.Value = session.Model.Nodes[1].IsSelected.Value = true;
        session.Model.Nodes[2].IsSelected.Value = false;
        menu.ShowAt(handle);
        HeadlessTestHelpers.Render(2);
        HeadlessCapture.SaveIfRequested(menu.Popup.Child!, nameof(NodeGraphInputTests), "node-menu");
        menu.Hide();
        Choose(Strings.Delete);
        Assert.That(session.Model.Nodes, Has.Count.EqualTo(1));

        void Choose(string text)
        {
            menu.ShowAt(handle);
            HeadlessTestHelpers.Render(2);
            HeadlessTestHelpers.Click(menu.Items.OfType<FAMenuFlyoutItem>().Single(item => item.Text == text), move: true);
            HeadlessTestHelpers.Render(2);
        }
    }

    [AvaloniaTest]
    public async Task The_keys_leave_the_nodes_alone_while_a_field_of_one_has_the_focus()
    {
        using GraphSession session = await GraphSession.CreateAsync(attachToScene: true);
        foreach (GraphNodeViewModel node in session.Model.Nodes) node.IsSelected.Value = true;
        TextBox input = session.View.GetVisualDescendants().OfType<TextBox>().Single();
        Assert.That(input.Focus(), Is.True);
        input.SelectAll();

        session.PressKey(Key.C, CommandKey);
        Assert.That(await session.Window.Clipboard!.GetDataFormatsAsync(), Has.No.Member(BeutlDataFormats.GraphNodes));
        session.PressKey(Key.X, CommandKey);
        session.PressKey(Key.D, CommandKey);
        HeadlessTestHelpers.Settle();
        Assert.That(session.Model.Nodes, Has.Count.EqualTo(2));
    }

    private static RawInputModifiers CommandKey => OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;

    [AvaloniaTest]
    public async Task The_menu_of_the_graph_fits_it_and_shows_the_keys()
    {
        using GraphSession session = await GraphSession.CreateAsync();
        var menu = (FAMenuFlyout)session.Zoom.ContextFlyout!;
        session.Zoom.SetMatrix(Matrix.CreateTranslation(5000, 0), true);
        menu.ShowAt(session.Zoom);
        HeadlessTestHelpers.Render(2);
        HeadlessCapture.SaveIfRequested(menu.Popup.Child!, nameof(NodeGraphInputTests), "graph-menu");
        FAMenuFlyoutItem all = Item(Strings.GraphFitAll), selection = Item(Strings.GraphFitSelection);
        Assert.Multiple(() =>
        {
            Assert.That(all.InputGesture, Is.EqualTo(new KeyGesture(Key.F)));
            Assert.That(selection.InputGesture, Is.EqualTo(new KeyGesture(Key.F, KeyModifiers.Shift)));
            Assert.That(all.IsEnabled, Is.True);
            Assert.That(selection.IsEnabled, Is.False);
        });

        HeadlessTestHelpers.Click(all, move: true);
        HeadlessTestHelpers.Render(2);
        Assert.That(session.NodesInView(), Is.EqualTo(new[] { true, true }));

        FAMenuFlyoutItem Item(string text) => menu.Items.OfType<FAMenuFlyoutItem>().Single(item => item.Text == text);
    }

    private static ContextCommandManager CreateDeleteKeymap()
    {
        var manager = new ContextCommandManager(new ContextCommandSettingsStore([], persist: false), new NotificationService());
        manager.Register(NodeGraphTabExtension.Instance);
        if (!OperatingSystem.IsMacOS())
        {
            // Exercise the macOS chord through the same input path on other test hosts.
            var entry = manager.GetDefinitions<NodeGraphTabExtension>().Single(IsDelete);
            manager.ChangeKeyGesture(entry, new KeyGesture(Key.Back), ContextCommandManager.CurrentPlatform, gestureIndex: 1);
        }
        return manager;
    }

    [AvaloniaTest]
    [TestCase(Key.OemPlus, RawInputModifiers.Shift, "+")]
    [TestCase(Key.OemPlus, RawInputModifiers.None, "=")]
    [TestCase(Key.Add, RawInputModifiers.None, "+")]
    [TestCase(Key.OemMinus, RawInputModifiers.None, "-")]
    [TestCase(Key.Subtract, RawInputModifiers.None, "-")]
    public async Task Typing_in_a_node_does_not_invoke_graph_shortcuts(Key key, RawInputModifiers modifiers, string text)
    {
        using GraphSession session = await GraphSession.CreateAsync();
        TextBox input = session.View.GetVisualDescendants().OfType<TextBox>().Single();
        Assert.That(input.Focus(), Is.True);
        input.CaretIndex = input.Text!.Length;
        Matrix before = session.Zoom.Matrix;

        KeyEventArgs args = session.PressKey(key, modifiers, text);
        Assert.Multiple(() =>
        {
            Assert.That(args.Handled, Is.False, "The native input method must still be allowed to deliver the character.");
            Assert.That(session.Zoom.Matrix, Is.EqualTo(before));
        });
        session.Window.KeyTextInput(text);
        Assert.That(input.Text, Is.EqualTo("1" + text));

        // Caret navigation belongs to the editor, too.
        session.PressKey(Key.Home);
        Assert.That(input.CaretIndex, Is.Zero);
        Assert.That(session.Zoom.Matrix, Is.EqualTo(before));

        // The same shortcut is still available after focus returns to the graph.
        Assert.That(session.Zoom.Focus(), Is.True);
        Assert.That(session.PressKey(Key.OemPlus).Handled, Is.True);
        Assert.That(session.Zoom.ZoomX, Is.EqualTo(before.M11 * session.Zoom.KeyboardZoomStep).Within(0.0001));
    }

    [AvaloniaTest]
    public async Task Custom_text_input_descendants_do_not_invoke_graph_shortcuts()
    {
        using GraphSession session = await GraphSession.CreateAsync();
        var input = new Border { Focusable = true, Width = 100, Height = 30 };
        var editor = new Border { Child = input };
        ContextCommandInput.SetIsTextInput(editor, true);
        session.Canvas.Children.Add(editor);
        HeadlessTestHelpers.Render();
        Assert.That(input.Focus(), Is.True);
        Matrix before = session.Zoom.Matrix;
        Assert.That(session.PressKey(Key.OemPlus).Handled, Is.False);
        Assert.That(session.Zoom.Matrix, Is.EqualTo(before));
    }

    [AvaloniaTest]
    public async Task Mouse_wheel_stays_in_the_node_text_box_at_both_scroll_limits()
    {
        using GraphSession session = await GraphSession.CreateAsync(_ => false);
        var expression = session.Model.Nodes.Select(node => node.GraphNode).OfType<ExpressionNode>().Single();
        expression.EditorSize.Value = new NodeEditorSize(CodeEditorHeight: 160);
        expression.Expression.Property!.SetValue(string.Join('\n', Enumerable.Range(1, 30).Select(line => $"// Line {line:00}")) + "\n1");
        HeadlessTestHelpers.Render(3);

        TextBox input = session.View.GetVisualDescendants().OfType<TextBox>().Single();
        ScrollViewer scroll = input.GetVisualDescendants().OfType<ScrollViewer>().Single();
        Point point = HeadlessTestHelpers.Center(scroll, session.Window);
        Matrix before = session.Zoom.Matrix;
        Assert.That(scroll.ScrollBarMaximum.Y, Is.GreaterThan(50));

        session.Window.MouseWheel(point, new Vector(0, -1));
        Assert.That(scroll.Offset.Y, Is.InRange(1, scroll.ScrollBarMaximum.Y - 1));
        Assert.That(session.Zoom.Matrix, Is.EqualTo(before));
        session.Window.MouseWheel(point, new Vector(0, -30));
        Assert.That(scroll.Offset.Y, Is.EqualTo(scroll.ScrollBarMaximum.Y));
        session.Window.MouseWheel(point, new Vector(0, -1));
        HeadlessTestHelpers.Render(3);
        HeadlessCapture.SaveIfRequested(session.Window, nameof(NodeGraphInputTests), "text-box-scroll-end");
        Assert.That(session.Zoom.Matrix, Is.EqualTo(before));

        session.Window.MouseWheel(point, new Vector(0, 30));
        Assert.That(scroll.Offset.Y, Is.Zero);
        session.Window.MouseWheel(point, new Vector(0, 1));
        Assert.That(session.Zoom.Matrix, Is.EqualTo(before));

        session.Scroll(new Vector(0, 1));
        Assert.That(session.Zoom.ZoomX, Is.GreaterThan(before.M11));
    }

    [AvaloniaTest]
    public async Task Touchpad_scroll_over_a_long_script_scrolls_the_field_instead_of_the_graph()
    {
        using GraphSession session = await GraphSession.CreateAsync(_ => true);
        var expression = session.Model.Nodes.Select(node => node.GraphNode).OfType<ExpressionNode>().Single();
        expression.EditorSize.Value = new NodeEditorSize(CodeEditorHeight: 160);
        expression.Expression.Property!.SetValue(string.Join('\n', Enumerable.Range(1, 30).Select(line => $"// Line {line:00}")) + "\n1");
        HeadlessTestHelpers.Render(3);
        TextBox input = session.View.GetVisualDescendants().OfType<TextBox>().Single();
        ScrollViewer scroll = input.GetVisualDescendants().OfType<ScrollViewer>().Single();
        Point point = HeadlessTestHelpers.Center(scroll, session.Window);
        Matrix before = session.Zoom.Matrix;

        session.Window.MouseWheel(point, new Vector(0, -1));
        Assert.That(scroll.Offset.Y, Is.GreaterThan(0));
        Assert.That(session.Zoom.Matrix, Is.EqualTo(before));
        session.Window.MouseWheel(point, new Vector(0, -30));
        session.Window.MouseWheel(point, new Vector(0, -1));
        HeadlessTestHelpers.Render(3);
        Assert.That(session.Zoom.Matrix, Is.EqualTo(before));
    }

    // A field with nothing to scroll leaves the gesture to the graph.
    [AvaloniaTest]
    public async Task Touchpad_scroll_over_a_short_field_pans_the_graph()
    {
        using GraphSession session = await GraphSession.CreateAsync(_ => true);
        TextBox input = session.View.GetVisualDescendants().OfType<TextBox>().Single();
        Point point = HeadlessTestHelpers.Center(input, session.Window);
        Matrix before = session.Zoom.Matrix;

        session.Window.MouseWheel(point, new Vector(0, -1));
        HeadlessTestHelpers.Render(3);

        Assert.That(session.Zoom.Matrix, Is.Not.EqualTo(before));
        Assert.That(session.Zoom.ZoomX, Is.EqualTo(before.M11));
    }

    [AvaloniaTest]
    [TestCase(0.5, 320, false)]
    [TestCase(1, 640, false)]
    [TestCase(2, 640, true)]
    public async Task Touchpad_scroll_follows_both_axes_without_zoom_or_animation(double scale, int width, bool light)
    {
        using GraphSession session = await GraphSession.CreateAsync(_ => true);
        session.Window.Width = width;
        session.Window.RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark;
        session.Zoom.EnableAnimations = true;
        HeadlessTestHelpers.Render(3);
        session.Zoom.SetMatrix(new Matrix(scale, 0, 0, scale, 45, 30), true);
        foreach (RawInputModifiers modifiers in new[] { RawInputModifiers.None, RawInputModifiers.Shift })
        {
            foreach (Vector delta in new[] { new Vector(0, -1), new Vector(-1, 0), new Vector(-0.4, -0.7), new Vector(0.25, 0.5) })
            {
                session.Zoom.SetMatrix(new Matrix(scale, 0, 0, scale, 45, 30), true);
                Point point = new(100, 80);
                Point before = session.Canvas.TranslatePoint(point, session.Window)!.Value;
                session.Scroll(delta, modifiers);
                Assert.Multiple(() =>
                {
                    Assert.That(session.Zoom.ZoomX, Is.EqualTo(scale));
                    Assert.That(session.Zoom.ZoomY, Is.EqualTo(scale));
                    Assert.That(session.Zoom.OffsetX, Is.EqualTo(45 + delta.X * 50).Within(0.001));
                    Assert.That(session.Zoom.OffsetY, Is.EqualTo(30 + delta.Y * 50).Within(0.001));
                    Assert.That(session.Model.Matrix.Value, Is.EqualTo(session.Zoom.Matrix));
                });
                session.AssertRenderedPoint(point, before + delta * 50);
            }
        }
    }

    [AvaloniaTest]
    public async Task Switching_input_devices_keeps_mouse_wheel_zoom_and_touchpad_pan()
    {
        bool touchpad = true;
        using GraphSession session = await GraphSession.CreateAsync(_ => touchpad);
        session.Scroll(new Vector(0, -0.25));
        Assert.That(session.Zoom.ZoomX, Is.EqualTo(1));
        Assert.That(session.Zoom.OffsetY, Is.EqualTo(-12.5));

        touchpad = false;
        session.Scroll(new Vector(0, 1));
        Assert.That(session.Zoom.ZoomX, Is.EqualTo(1.2).Within(0.0001));
        Matrix before = session.Zoom.Matrix;
        touchpad = true;
        session.Scroll(new Vector(-0.25, 0));
        Assert.That(session.Zoom.ZoomX, Is.EqualTo(before.M11));
        Assert.That(session.Zoom.OffsetX, Is.EqualTo(before.M31 - 12.5).Within(0.001));
        Assert.That(session.Zoom.OffsetY, Is.EqualTo(before.M32));
    }

    [AvaloniaTest]
    public async Task Command_scroll_keeps_zoom_anchored_to_pointer()
    {
        using GraphSession session = await GraphSession.CreateAsync(
            _ => throw new AssertionException("Command zoom must not depend on the input device."));
        session.Zoom.SetMatrix(new Matrix(1.5, 0, 0, 1.5, 45, 30), true);
        session.Zoom.EnableAnimations = true;
        Point anchor = session.Window.TranslatePoint(session.ScrollPosition, session.Canvas)!.Value;
        RawInputModifiers modifier = KeyGestureHelper.GetCommandModifier() == KeyModifiers.Meta
            ? RawInputModifiers.Meta : RawInputModifiers.Control;
        session.Scroll(new Vector(0, 1), modifier);
        Assert.That(session.Zoom.ZoomX, Is.EqualTo(1.8).Within(0.0001));
        session.AssertRenderedPoint(anchor, session.ScrollPosition);
    }

    [AvaloniaTest]
    public async Task SmartMagnify_matches_reset_zoom()
    {
        using GraphSession session = await GraphSession.CreateAsync();
        session.Zoom.EnableAnimations = false;
        var zoomed = new Matrix(2, 0, 0, 2, 45, 30);
        session.Zoom.SetMatrix(zoomed, true);
        var menu = (FAMenuFlyout)session.Zoom.ContextFlyout!;
        menu.Items.OfType<FAMenuFlyoutItem>().Single(item => item.Text == Strings.ResetZoomMenu)
            .RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        Matrix reset = session.Zoom.Matrix;
        Assert.That(reset.M11, Is.EqualTo(1));

        session.Zoom.SetMatrix(zoomed, true);
        for (int i = 0; i < 2; i++)
        {
            SmartMagnify.Raise(session.Zoom);
            Assert.That(session.Zoom.Matrix, Is.EqualTo(reset));
            Assert.That(session.Model.Matrix.Value, Is.EqualTo(session.Zoom.Matrix));
        }
    }

    [AvaloniaTest]
    [TestCase(0.5)]
    [TestCase(1)]
    [TestCase(2)]
    public async Task Touchpad_pinch_uses_native_magnification_and_keeps_the_pointer_anchored(double scale)
    {
        using GraphSession session = await GraphSession.CreateAsync();
        session.Zoom.SetMatrix(new Matrix(scale, 0, 0, scale, 45, 30), true);
        session.Zoom.EnableAnimations = true;
        Point position = new(180, 120);
        Point anchor = session.Window.TranslatePoint(position, session.Canvas)!.Value;
        using var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
        foreach (double delta in new[] { 0.2, -0.1, 0.001 })
        {
            var args = new PointerDeltaEventArgs(InputElement.PointerTouchPadGestureMagnifyEvent,
                session.Canvas, pointer, session.Window, position, 1, default, KeyModifiers.None, new Vector(delta, delta));
            session.Canvas.RaiseEvent(args);
            scale *= 1 + delta;
            Assert.Multiple(() =>
            {
                Assert.That(args.Handled, Is.True);
                Assert.That(session.Zoom.ZoomX, Is.EqualTo(scale).Within(0.0001));
                Assert.That(session.Zoom.ZoomY, Is.EqualTo(scale).Within(0.0001));
                Assert.That(session.Model.Matrix.Value, Is.EqualTo(session.Zoom.Matrix));
            });
            session.AssertRenderedPoint(anchor, position);
        }
    }

    [AvaloniaTest]
    public void Native_input_registration_is_released_on_detach_and_window_close()
    {
        int registrations = 0;
        int removals = 0;
        var view = new NodeGraphView(_ => false, _ =>
        {
            registrations++;
            return System.Reactive.Disposables.Disposable.Create(() => removals++);
        });
        var first = new Window { Content = view };
        var second = new Window();
        try
        {
            first.Show();
            Assert.That(registrations, Is.EqualTo(1));
            first.Content = null;
            Assert.That(removals, Is.EqualTo(1));
            second.Content = view;
            second.Show();
            Assert.That(registrations, Is.EqualTo(2));
            second.Close();
            Assert.That(removals, Is.EqualTo(2));
        }
        finally
        {
            first.Close();
            second.Close();
        }
        Assert.That(removals, Is.EqualTo(2));
    }

    private sealed class GraphSession : IDisposable
    {
        private GraphSession(NodeGraphViewModel model, Func<PointerWheelEventArgs, bool>? detector)
        {
            Model = model;
            View = detector is null ? new NodeGraphView() : new NodeGraphView(detector);
            View.DataContext = model;
            Window = new Window { Content = View, Width = 640, Height = 360, RequestedThemeVariant = ThemeVariant.Dark };
            Window.Show();
            HeadlessTestHelpers.Render(3);
            Zoom = View.FindControl<ZoomBorder>("zoomBorder")!;
            Canvas = View.FindControl<Canvas>("canvas")!;
        }

        public NodeGraphViewModel Model { get; }
        public NodeGraphView View { get; }
        public Window Window { get; }
        public ZoomBorder Zoom { get; }
        public Canvas Canvas { get; }
        public Point ScrollPosition => new(Window.ClientSize.Width - 30, Window.ClientSize.Height - 30);

        public static async Task<GraphSession> CreateAsync(Func<PointerWheelEventArgs, bool>? detector = null, bool attachToScene = false)
        {
            (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("node-input");
            var expression = new ExpressionNode { Position = { Value = (24, 24) } };
            expression.Expression.Property!.SetValue("1");
            var output = new OutputNode { Position = { Value = (320, 96) } };
            var graph = new GraphModel();
            graph.Nodes.AddRange([expression, output]);
            graph.Connect(output.InputPort, expression.Output);
            if (attachToScene)
                await TestShell.AddElementAsync(editor, () => new NodeGraphDrawable { Model = { Value = graph } },
                    MediaTime.Zero, MediaTime.FromSeconds(2));
            return new GraphSession(new NodeGraphViewModel(graph, editor), detector);
        }

        // In the order of the nodes.
        public bool[] NodesInView()
            => [.. Model.Nodes.Select(node =>
            {
                GraphNodeView view = Canvas.Children.OfType<GraphNodeView>().Single(item => item.DataContext == node);
                var shown = new Rect(view.TranslatePoint(default, Zoom)!.Value, view.TranslatePoint(new Point(view.Bounds.Width, view.Bounds.Height), Zoom)!.Value);
                return new Rect(Zoom.Bounds.Size).Contains(shown);
            })];

        public void Scroll(Vector delta, RawInputModifiers modifiers = RawInputModifiers.None)
            => Window.MouseWheel(ScrollPosition, delta, modifiers);

        public KeyEventArgs PressKey(Key key, RawInputModifiers modifiers = RawInputModifiers.None, string? symbol = null)
        {
            KeyEventArgs? received = null;
            void Observe(object? sender, KeyEventArgs args) => received = args;
            Window.AddHandler(InputElement.KeyDownEvent, Observe, RoutingStrategies.Bubble, handledEventsToo: true);
            try
            {
                Window.KeyPress(key, modifiers, PhysicalKey.None, symbol);
                Window.KeyRelease(key, modifiers, PhysicalKey.None, symbol);
            }
            finally
            {
                Window.RemoveHandler(InputElement.KeyDownEvent, Observe);
            }
            return received ?? throw new AssertionException("No key event reached the focused control.");
        }

        public void AssertRenderedPoint(Point canvasPoint, Point expected)
        {
            Point actual = Canvas.TranslatePoint(canvasPoint, Window)!.Value;
            Assert.Multiple(() =>
            {
                Assert.That(actual.X, Is.EqualTo(expected.X).Within(0.001));
                Assert.That(actual.Y, Is.EqualTo(expected.Y).Within(0.001));
            });
        }

        public void Dispose()
        {
            View.DataContext = null;
            Window.Close();
            Model.Dispose();
        }
    }
}
