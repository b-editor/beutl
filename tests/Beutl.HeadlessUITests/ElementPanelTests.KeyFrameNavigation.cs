using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.PropertyEditors;
using Beutl.Engine;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;
using Point = Avalonia.Point;

namespace Beutl.HeadlessUITests;

// The ways from one keyframe of a single field to another.
public sealed partial class ElementPanelTests
{
    private static RawInputModifiers VisitKeys
        => RawInputModifiers.Shift | (OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control);

    [AvaloniaTest]
    public async Task The_keys_to_other_keyframes_keep_to_the_field_under_the_pointer()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        IExpressionProperty<float> width = ((RectShape)panel.Object).Width;
        IExpressionProperty<float> height = ((RectShape)panel.Object).Height;
        Animate(width, (0, 10), (1, 60));
        Animate(height, (0, 10), (0.5, 30), (1.5, 60));
        HeadlessTestHelpers.Render(3);
        PropertyEditor field = panel.Field(width);

        // Enter leaves nothing with the focus.
        panel.Type(field, "20");
        Assert.That(panel.Window.FocusManager?.GetFocusedElement(), Is.Null);
        panel.Window.KeyPressQwerty(PhysicalKey.ArrowRight, VisitKeys);
        HeadlessTestHelpers.Render(2);
        Assert.That(panel.Clock.CurrentTime.Value, Is.EqualTo(MediaTime.FromSeconds(1)));

        panel.EditorContext.SeekToAdjacentKeyFrame(forward: true);
        Assert.That(panel.Clock.CurrentTime.Value, Is.EqualTo(MediaTime.FromSeconds(1)), "The field has no keyframe after this.");

        panel.Window.KeyPressQwerty(PhysicalKey.ArrowLeft, VisitKeys);
        HeadlessTestHelpers.Render(2);
        Assert.That(panel.Clock.CurrentTime.Value, Is.EqualTo(MediaTime.Zero));

        panel.Window.MouseMove(new Point(200, 980));
        HeadlessTestHelpers.Render(2);
        panel.EditorContext.SeekToAdjacentKeyFrame(forward: true);
        Assert.That(panel.Clock.CurrentTime.Value, Is.EqualTo(MediaTime.FromSeconds(0.5)), "Elsewhere every keyframe of the element counts.");
    }

    [AvaloniaTest]
    public async Task The_keys_confirm_a_number_being_typed_and_go_on_to_the_next_keyframe_of_its_field()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        IExpressionProperty<float> width = ((RectShape)panel.Object).Width;
        IExpressionProperty<float> height = ((RectShape)panel.Object).Height;
        KeyFrameAnimation<float> animation = Animate(width, (0, 10), (1, 60));
        Animate(height, (0, 10), (0.5, 30));
        panel.History.Commit("test setup");
        HeadlessTestHelpers.Render(3);
        PropertyEditor field = panel.Field(width);
        HeadlessTestHelpers.Click(field);
        TextBox box = field.GetVisualDescendants().OfType<TextBox>().First();
        panel.Window.MouseMove(panel.Field(height).TranslatePoint(new Point(30, 12), panel.Window)!.Value);

        panel.Window.KeyTextInput("20");
        panel.Window.KeyPressQwerty(PhysicalKey.ArrowRight, VisitKeys);
        HeadlessTestHelpers.Render(2);
        Assert.Multiple(() =>
        {
            Assert.That(panel.Clock.CurrentTime.Value, Is.EqualTo(MediaTime.FromSeconds(1)), "The edited field counts before the pointed one.");
            Assert.That(Values(animation), Is.EqualTo(new[] { 20f, 60f }));
            Assert.That(panel.History.HasPendingOperations, Is.False);
            Assert.That(box.IsFocused, Is.True);
            Assert.That(box.SelectedText, Is.EqualTo("60"));
        });

        panel.Window.KeyTextInput("70");
        panel.Window.KeyPressQwerty(PhysicalKey.ArrowLeft, VisitKeys);
        HeadlessTestHelpers.Render(2);
        Assert.Multiple(() =>
        {
            Assert.That(Values(animation), Is.EqualTo(new[] { 20f, 70f }));
            Assert.That(box.SelectedText, Is.EqualTo("20"));
        });
        panel.History.Undo();
        Assert.That(Values(animation), Is.EqualTo(new[] { 20f, 60f }), "Each keyframe's edit is a step of its own.");
    }

    [AvaloniaTest]
    public async Task The_keys_keep_to_the_same_number_of_a_field_with_several()
    {
        var shadow = new DropShadow();
        using Panel_ panel = await Panel_.OpenAsync(() => WithEffects(new RectShape(), shadow));
        KeyFrameAnimation<Graphics.Point> animation = Animate(shadow.Position, (0, new Graphics.Point(0, 5)), (1, new Graphics.Point(20, 10)));
        panel.History.Commit("test setup");
        OpenHeadings(panel.View);
        HeadlessTestHelpers.Render(3);
        TextBox y = Boxes(panel.Field(shadow.Position))[1];
        y.Focus(NavigationMethod.Tab);
        y.SelectAll();

        panel.Window.KeyTextInput("7");
        panel.Window.KeyPressQwerty(PhysicalKey.ArrowRight, VisitKeys);
        HeadlessTestHelpers.Render(2);
        Assert.Multiple(() =>
        {
            Assert.That(((KeyFrame<Graphics.Point>)animation.KeyFrames[0]).Value.Value, Is.EqualTo(new Graphics.Point(0, 7)));
            Assert.That(y.IsFocused, Is.True);
            Assert.That(y.SelectedText, Is.EqualTo("10"));
        });
    }

    [AvaloniaTest]
    public async Task The_keys_select_text_in_a_field_without_keyframes()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        Animate(((RectShape)panel.Object).Height, (0, 10), (1, 30));
        HeadlessTestHelpers.Render(3);
        PropertyEditor field = panel.Field(((RectShape)panel.Object).Width);
        HeadlessTestHelpers.Click(field);
        TextBox box = field.GetVisualDescendants().OfType<TextBox>().First();
        box.SelectionStart = box.SelectionEnd = box.CaretIndex = 0;

        panel.Window.KeyPressQwerty(PhysicalKey.ArrowRight, VisitKeys);
        HeadlessTestHelpers.Render(2);
        Assert.Multiple(() =>
        {
            Assert.That(panel.Clock.CurrentTime.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(box.SelectedText, Is.Not.Empty);
        });
    }

    // Keyframes between frames, as after a change of the frame rate, and two at one time, as older files have.
    [AvaloniaTest]
    [TestCase(0.04, 0.08, 0.12)]
    [TestCase(0.06, 0.12, 0.18)]
    [TestCase(0.5, 0.5, 1.0)]
    public async Task Keyframes_between_frames_or_at_one_time_are_passed_both_ways(double first, double second, double third)
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        Assert.That(panel.EditorContext.Scene.GetFrameRate(), Is.EqualTo(new Rational(30)));
        IExpressionProperty<float> width = ((RectShape)panel.Object).Width;
        Animate(width, (0, 10), (first, 20), (second, 30), (third, 40));
        PropertyEditorViewModel field = panel.Editor(width);
        MediaTime[] times = [.. new[] { first, second, third }.Distinct().Select(MediaTime.FromSeconds)];

        foreach (MediaTime time in times)
        {
            Assert.That(field.CanVisitKeyFrame(forward: true), Is.True);
            field.VisitKeyFrame(forward: true);
            Assert.That(panel.Clock.CurrentTime.Value, Is.EqualTo(time));
        }

        Assert.That(field.CanVisitKeyFrame(forward: true), Is.False);
        foreach (MediaTime time in times.Reverse().Skip(1).Append(MediaTime.Zero))
        {
            Assert.That(field.CanVisitKeyFrame(forward: false), Is.True);
            field.VisitKeyFrame(forward: false);
            Assert.That(panel.Clock.CurrentTime.Value, Is.EqualTo(time));
        }

        Assert.That(field.CanVisitKeyFrame(forward: false), Is.False);
    }

    [AvaloniaTest]
    public async Task A_value_typed_after_going_to_a_keyframe_between_frames_changes_that_keyframe()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        IExpressionProperty<float> width = ((RectShape)panel.Object).Width;
        KeyFrameAnimation<float> animation = Animate(width, (0, 10), (0.04, 20), (0.08, 30));
        panel.History.Commit("test setup");
        HeadlessTestHelpers.Render(3);
        PropertyEditor field = panel.Field(width);
        HeadlessTestHelpers.Click(field);

        panel.Window.KeyPressQwerty(PhysicalKey.ArrowRight, VisitKeys);
        HeadlessTestHelpers.Render(2);
        Assert.That(field.GetVisualDescendants().OfType<TextBox>().First().SelectedText, Is.EqualTo("20"));
        panel.Window.KeyTextInput("25");
        panel.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        HeadlessTestHelpers.Render(2);
        Assert.That(Values(animation), Is.EqualTo(new[] { 10f, 25f, 30f }));
    }

    [AvaloniaTest]
    public async Task The_keyframe_button_knows_a_keyframe_between_frames_and_removes_it()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        IExpressionProperty<float> width = ((RectShape)panel.Object).Width;
        KeyFrameAnimation<float> animation = Animate(width, (0, 10), (0.04, 20), (0.08, 30));
        panel.History.Commit("test setup");
        PropertyEditorViewModel field = panel.Editor(width);
        field.VisitKeyFrame(forward: true);
        HeadlessTestHelpers.Render(3);
        Assert.That(field.IsAtKeyFrame.Value, Is.True);

        field.InsertKeyFrame(panel.Clock.CurrentTime.Value);
        Assert.That(Values(animation), Is.EqualTo(new[] { 10f, 20f, 30f }));

        HeadlessTestHelpers.Click(panel.Field(width).GetVisualDescendants().OfType<PropertyEditorMenu>().Single());
        HeadlessTestHelpers.Render(2);
        Assert.That(Values(animation), Is.EqualTo(new[] { 10f, 30f }));
    }

    [AvaloniaTest]
    public async Task The_menu_of_a_field_goes_to_its_other_keyframes_also_while_locked()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        IExpressionProperty<float> width = ((RectShape)panel.Object).Width;
        Animate(width, (0, 10), (1, 60));
        panel.Element.IsLocked.Value = true;
        HeadlessTestHelpers.Render(3);
        PropertyEditor field = panel.Field(width);
        PropertyEditorMenu menu = field.GetVisualDescendants().OfType<PropertyEditorMenu>().Single();

        field.ContextFlyout!.ShowAt(field);
        HeadlessTestHelpers.Render(2);
        HeadlessCapture.SaveIfRequested(panel.Window, nameof(ElementPanelTests), "keyframe-navigation-menu");
        FAMenuFlyoutItem next = menu.FindMenuItem("nextKeyFrameItem")!;
        Assert.Multiple(() =>
        {
            Assert.That(menu.FindMenuItem("previousKeyFrameItem")!.IsVisible, Is.False);
            Assert.That(next.IsVisible && next.IsEnabled, Is.True);
            Assert.That(next.InputGesture, Is.Not.Null);
        });
        next.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        field.ContextFlyout.Hide();
        HeadlessTestHelpers.Render(2);
        Assert.That(panel.Clock.CurrentTime.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
    }
}
