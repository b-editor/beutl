using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

// The ways from the small windows of a moving field to where its keyframes are edited in full, and from one to the other.
public sealed partial class ElementPanelTests
{
    [AvaloniaTest]
    public async Task The_window_of_a_movement_leads_to_the_graph_editor_and_goes()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        IExpressionProperty<float> width = ((RectShape)panel.Object).Width;
        IKeyFrameAnimation animation = Animate(width, (0, 10), (1, 60));
        HeadlessTestHelpers.Render(3);

        ClickNamed(OpenMovement(panel, width), "graphEditorButton");
        Assert.Multiple(() =>
        {
            var graph = panel.EditorContext.FindToolTab<GraphEditorTabViewModel>();
            Assert.That(graph?.Element.Value, Is.SameAs(panel.Element));
            Assert.That(graph?.SelectedItem.Value?.Object, Is.SameAs(animation));
            Assert.That(Shown<MovementView>(panel), Is.Null);
        });
    }

    [AvaloniaTest]
    public async Task The_window_of_a_movement_leads_to_the_inline_view_and_goes()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        IExpressionProperty<float> width = ((RectShape)panel.Object).Width;
        IKeyFrameAnimation animation = Animate(width, (0, 10), (1, 60));
        HeadlessTestHelpers.Render(3);

        ClickNamed(OpenMovement(panel, width), "inlineViewButton");
        Assert.Multiple(() =>
        {
            InlineAnimationLayerViewModel inline = panel.EditorContext.FindToolTab<TimelineTabViewModel>()!.Inlines.Single();
            Assert.That(inline.Element.Model, Is.SameAs(panel.Element));
            Assert.That(inline.Property.GetEngineProperty()?.GetKeyFrameAnimation(), Is.SameAs(animation));
            Assert.That(Shown<MovementView>(panel), Is.Null);
        });
    }

    [AvaloniaTest]
    public async Task The_window_of_a_loop_leads_to_both_and_stays()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        IExpressionProperty<float> width = ((RectShape)panel.Object).Width;
        IKeyFrameAnimation animation = Animate(width, (0.4, 10), (0.8, 60));
        width.Expression = Expression.Create<float>("Value * 2");
        HeadlessTestHelpers.Render(3);

        TimelineTabViewModel timeline = panel.EditorContext.FindToolTab<TimelineTabViewModel>()!;
        LoopView window = OpenLoop(panel, width);
        ClickNamed(window, "graphEditorButton");
        var graph = panel.EditorContext.FindToolTab<GraphEditorTabViewModel>();
        Assert.Multiple(() =>
        {
            Assert.That(graph?.SelectedItem.Value?.Object, Is.SameAs(animation));
            Assert.That(panel.EditorContext.DockHost.FindFrontTool(timeline), Is.SameAs(graph), "The two share a dock.");
        });

        ClickNamed(window, "inlineViewButton");
        Assert.Multiple(() =>
        {
            Assert.That(timeline.Inlines, Has.Count.EqualTo(1));
            Assert.That(panel.EditorContext.DockHost.FindFrontTool(timeline), Is.SameAs(timeline));
            Assert.That(Shown<LoopView>(panel), Is.SameAs(window));
        });
    }

    [AvaloniaTest]
    public async Task The_window_of_a_movement_says_how_the_value_loops_and_makes_way_for_the_window_of_that()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        IExpressionProperty<float> width = ((RectShape)panel.Object).Width;
        Animate(width, (0.4, 10), (0.8, 60));
        HeadlessTestHelpers.Render(3);

        MovementView movement = OpenMovement(panel, width);
        Assert.That(LoopTextOf(movement), Is.EqualTo(Strings.Loop_None));
        ClickNamed(movement, "loopButton");
        LoopView loop = Shown<LoopView>(panel)!;
        Assert.That(Shown<MovementView>(panel), Is.Null);
        ClickKind(loop, Strings.Loop_PingPong);

        // The menu leads to the same window, and not to another one.
        OpenMenuItem(panel, width).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        HeadlessTestHelpers.Render(4);
        Assert.That(Shown<LoopView>(panel), Is.SameAs(loop));

        movement = OpenMovement(panel, width);
        Assert.Multiple(() =>
        {
            Assert.That(Shown<LoopView>(panel), Is.Null);
            Assert.That(LoopTextOf(movement), Is.EqualTo(Strings.Loop_PingPong));
            Assert.That(movement.FindControl<LoopKindIcon>("loopIcon")!.Mode, Is.EqualTo(LoopMode.PingPong));
        });

        width.Expression = Expression.Create<float>("Value * 2");
        HeadlessTestHelpers.Render(2);
        Assert.Multiple(() =>
        {
            Assert.That(LoopTextOf(movement), Is.EqualTo(NodeGraphStrings.Port_Expression));
            Assert.That(movement.FindControl<LoopKindIcon>("loopIcon")!.IsVisible, Is.False);
        });

        ClickNamed(movement, "loopButton");
        Assert.That(((LoopViewModel)Shown<LoopView>(panel)!.DataContext!).OtherExpression.Value, Is.EqualTo("Value * 2"));
    }

    [AvaloniaTest]
    public async Task The_ways_out_of_the_window_of_a_movement_are_closed_while_the_element_is_locked()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        IExpressionProperty<float> width = ((RectShape)panel.Object).Width;
        Animate(width, (0.4, 10), (0.8, 60));
        HeadlessTestHelpers.Render(3);
        MovementView movement = OpenMovement(panel, width);
        Button[] buttons = [.. new[] { "loopButton", "graphEditorButton", "inlineViewButton" }.Select(name => Named(movement, name))];
        Assert.That(buttons.Select(button => button.IsEffectivelyEnabled), Is.All.True);

        panel.Element.IsLocked.Value = true;
        HeadlessTestHelpers.Render(2);
        Assert.That(buttons.Select(button => button.IsEffectivelyEnabled), Is.All.False);
    }

    [AvaloniaTest]
    public async Task A_loop_is_not_offered_for_a_value_that_is_linked()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        var shape = (RectShape)panel.Object;
        Animate(shape.Width, (0.4, 10), (0.8, 60));
        PropertyEditorViewModel editor = panel.Editor(shape.Width);
        using var movement = new MovementViewModel(editor);
        Assert.That(movement.OffersLoop.Value, Is.True);

        editor.LinkToNewSceneInput();
        HeadlessTestHelpers.Render(2);
        Assert.That(movement.OffersLoop.Value, Is.False);
    }

    // The fields behind it and the preview stay in reach while it is open.
    [AvaloniaTest]
    public async Task The_window_of_a_movement_is_dragged_by_its_head_and_stays_open_until_it_is_closed()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        IExpressionProperty<float> width = ((RectShape)panel.Object).Width;
        Animate(width, (0, 10), (0.5, 60), (1.5, 90));
        HeadlessTestHelpers.Render(3);
        MovementView movement = OpenMovement(panel, width);
        HeadlessCapture.SaveIfRequested(panel.Window, nameof(ElementPanelTests), "movement-window");
        var presenter = movement.FindAncestorOfType<DraggablePickerFlyoutPresenter>()!;
        Popup popup = panel.Window.OpenedPopups.OfType<Popup>().Single(open => open.Child == presenter);
        Assert.That(movement.IsKeyboardFocusWithin, Is.True, "A key goes to the values, and not to the close button.");

        ClickNamed(presenter, "nextButton");
        Assert.That(((MovementViewModel)movement.DataContext!).Position.Value, Is.EqualTo("2 / 2"));

        Panel head = presenter.GetVisualDescendants().OfType<Panel>().Single(part => part.Name == "DragArea");
        Point from = head.TranslatePoint(new Point(40, 20), panel.Window)!.Value;
        var offset = new Vector(popup.HorizontalOffset, popup.VerticalOffset);
        var moved = new Vector(-20, 30);
        TimelineTestHost.WaitForHitTest(panel.Window, head, from);
        panel.Window.MouseDown(from, MouseButton.Left);
        panel.Window.MouseMove(from + moved, RawInputModifiers.LeftMouseButton);
        panel.Window.MouseUp(from + moved, MouseButton.Left);
        HeadlessTestHelpers.Render(3);
        Assert.That(new Vector(popup.HorizontalOffset, popup.VerticalOffset), Is.EqualTo(offset + moved));

        panel.Window.MouseDown(new Point(2, panel.Window.Height - 2), MouseButton.Left);
        panel.Window.MouseUp(new Point(2, panel.Window.Height - 2), MouseButton.Left);
        HeadlessTestHelpers.Render(3);
        Assert.That(Shown<MovementView>(panel), Is.SameAs(movement));

        ClickNamed(presenter, "CloseButton");
        Assert.That(Shown<MovementView>(panel), Is.Null);

        OpenMovement(panel, width).Focus();
        panel.Window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        HeadlessTestHelpers.Render(3);
        Assert.That(Shown<MovementView>(panel), Is.Null);

        OpenMovement(panel, width);
        Assert.That(OpenMovement(panel, width), Is.Null, "The button that opened it closes it.");
    }

    private static MovementView OpenMovement(Panel_ panel, IProperty property)
    {
        // Not by a click, as another window can lie over the button in a panel without anything beside it.
        MovementButton button = panel.Field(property).GetVisualDescendants().OfType<MovementButton>().Single();
        ((IInvokeProvider)ControlAutomationPeer.CreatePeerForElement(button)).Invoke();
        HeadlessTestHelpers.Render(4);
        return Shown<MovementView>(panel)!;
    }

    private static T? Shown<T>(Panel_ panel)
        where T : Control
        => panel.Window.OpenedPopups.Where(popup => popup.IsOpen).Select(popup => popup.Child).OfType<Control>()
            .SelectMany(child => child.GetVisualDescendants().OfType<T>()).SingleOrDefault();

    private static Button Named(Control window, string name)
        => window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == name);

    private static void ClickNamed(Control window, string name)
    {
        HeadlessTestHelpers.Click(Named(window, name));
        HeadlessTestHelpers.Render(4);
    }

    private static string? LoopTextOf(MovementView window) => window.FindControl<Avalonia.Controls.TextBlock>("loopText")!.Text;
}
