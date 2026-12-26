using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine.Expressions;
using Beutl.Media;
using Beutl.PropertyAdapters;
using Beutl.Testing.Headless;
using Moq;
using Reactive.Bindings;
using AvaColor = Avalonia.Media.Color;
using Point = Avalonia.Point;

namespace Beutl.HeadlessUITests;

// The row of an animated property shows the value at the playhead, and an edit there adds a keyframe unless one is on that
// frame already.
[TestFixture]
public sealed class ValueAtPlayheadTests
{
    [AvaloniaTest]
    public void The_row_shows_what_the_keyframes_make_at_the_playhead()
    {
        using var row = new KeyedRow<float>(4, 200, 400, 600);
        var editor = (NumberEditor<float>)row.Control;
        Assert.That(editor.Value, Is.EqualTo(500));

        foreach (double time in new[] { 0, 0.5, 1.5, 2, 4.5, 8 })
        {
            row.MoveTo(time);
            Assert.That(row.Model.EditingKeyFrame.Value, Is.Null, $"No keyframe is at {time}.");
            Assert.That(
                editor.Value,
                Is.EqualTo(row.Animation.Interpolate(MediaTime.FromSeconds(time))),
                $"At {time}."
            );
        }

        row.MoveTo(3);
        Assert.That(row.Model.EditingKeyFrame.Value, Is.SameAs(row.Animation.KeyFrames[1]));
        Assert.That(editor.Value, Is.EqualTo(400));
    }

    [AvaloniaTest]
    public void The_shown_value_follows_each_change_of_the_keyframes_around_the_playhead()
    {
        using var row = new KeyedRow<float>(2, 200, 400, 600);
        var editor = (NumberEditor<float>)row.Control;
        var next = (KeyFrame<float>)row.Animation.KeyFrames[1];
        var added = new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(2.5) }, Value = { Value = 1000 } };

        Check("a value", () => next.Value.Value = 500);
        Check("a time", () => next.KeyTime.Value = MediaTime.FromSeconds(3.5));
        Check("a control point", () => ((SplineEasing)next.Easing.Value).Y1 = 0.8f);
        Check("an easing", () => next.Easing.Value = new LinearEasing());
        Check("a new keyframe", () => row.Animation.KeyFrames.Add(added, out _));
        Check("a removed keyframe", () => row.Animation.KeyFrames.Remove(added));
        Check(
            "the object's start",
            () => row.Owner.TimeRange.Value = new TimeRange(MediaTime.FromSeconds(6), MediaTime.FromSeconds(10)),
            1
        );

        void Check(string change, Action edit, double time = 2)
        {
            float before = editor.Value;
            edit();
            Assert.That(editor.Value, Is.EqualTo(row.Animation.Interpolate(MediaTime.FromSeconds(time))), change);
            Assert.That(editor.Value, Is.Not.EqualTo(before), change);
        }
    }

    [AvaloniaTest]
    public void Typing_between_keyframes_adds_one_and_undo_takes_it_out_again()
    {
        using var row = new KeyedRow<float>(2, 200, 400, 600);
        row.Show();

        row.Type("320");
        Assert.That(row.History.UndoCount, Is.Zero, "What is typed is not confirmed yet.");
        row.Leave();

        (double, float)[] edited = [(1, 200f), (2, 320f), (3, 400f), (5, 600f)];
        Assert.Multiple(() =>
        {
            Assert.That(row.Keys, Is.EqualTo(edited));
            Assert.That(
                row.Animation.KeyFrames[2].Easing.Value.ValuesEqual(row.Easings[1]),
                Is.False,
                "The new keyframe takes the first part of the easing after it."
            );
            Assert.That(row.Model.EditingKeyFrame.Value, Is.SameAs(row.Animation.KeyFrames[1]));
            Assert.That(((NumberEditor<float>)row.Control).Value, Is.EqualTo(320));
            Assert.That(row.History.UndoCount, Is.EqualTo(1));
            Assert.That(row.History.HasPendingOperations, Is.False);
        });

        row.History.Undo();
        row.AssertUntouched(undoCount: 0);
        row.History.Redo();
        Assert.That(row.Keys, Is.EqualTo(edited));
    }

    [AvaloniaTest]
    [TestCase(0, 0)]
    [TestCase(7, 3)]
    public void Before_the_first_and_after_the_last_keyframe_an_edit_adds_one(double playhead, int index)
    {
        using var row = new KeyedRow<float>(playhead, 200, 400, 600);
        row.Show();
        Assert.That(row.Box.Text, Is.EqualTo(index == 0 ? "200" : "600"));

        row.Type("50");
        row.Leave();

        Assert.That(row.Keys[index], Is.EqualTo((playhead, 50f)));
        Assert.That(row.Keys.Where((_, i) => i != index), Is.EqualTo(new[] { (1.0, 200f), (3.0, 400f), (5.0, 600f) }));
        row.History.Undo();
        row.AssertUntouched(undoCount: 0);
    }

    // The object ends at 10 seconds of its own time, where it is no longer there.
    [AvaloniaTest]
    [TestCase(-1, 0)]
    [TestCase(10, 2)]
    [TestCase(12, 2)]
    public void Outside_the_time_of_its_object_an_edit_changes_the_nearest_keyframe(double playhead, int index)
    {
        using var row = new KeyedRow<float>(playhead, 200, 400, 600);
        row.Show();
        Assert.That(row.Model.EditingKeyFrame.Value, Is.SameAs(row.Animation.KeyFrames[index]));
        Assert.That(row.Box.Text, Is.EqualTo(index == 0 ? "200" : "600"));

        row.Type("50");
        row.Leave();

        (double, float)[] expected = [(1, 200f), (3, 400f), (5, 600f)];
        expected[index].Item2 = 50;
        Assert.That(row.Keys, Is.EqualTo(expected));
        row.History.Undo();
        row.AssertUntouched(undoCount: 0);
    }

    [AvaloniaTest]
    public void A_playhead_between_two_frames_adds_the_keyframe_on_the_nearest_and_edits_it_from_then_on()
    {
        using var row = new KeyedRow<float>(2.01, 200, 400, 600);
        row.Show();
        row.Type("320");
        row.Leave();
        Assert.That(row.Keys, Is.EqualTo(new[] { (1.0, 200f), (2.0, 320f), (3.0, 400f), (5.0, 600f) }));

        row.MoveTo(1.99);
        row.Type("340");
        row.Leave();
        Assert.That(row.Keys, Is.EqualTo(new[] { (1.0, 200f), (2.0, 340f), (3.0, 400f), (5.0, 600f) }));
        Assert.That(row.History.UndoCount, Is.EqualTo(2));
    }

    // As a drag in the graph editor moves it.
    [AvaloniaTest]
    public void A_keyframe_is_edited_while_it_is_at_the_playhead_and_not_once_it_is_moved_away()
    {
        using var row = new KeyedRow<float>(3, 200, 400, 600);
        row.Show();
        IKeyFrame moved = row.Animation.KeyFrames[1];
        Assert.That(row.Model.EditingKeyFrame.Value, Is.SameAs(moved));

        moved.KeyTime.Value = MediaTime.FromSeconds(3.5);
        HeadlessTestHelpers.Render();
        Assert.Multiple(() =>
        {
            Assert.That(row.Model.EditingKeyFrame.Value, Is.Null);
            Assert.That(row.Model.IsAtKeyFrame.Value, Is.False);
            Assert.That(
                ((NumberEditor<float>)row.Control).Value,
                Is.EqualTo(row.Animation.Interpolate(MediaTime.FromSeconds(3)))
            );
        });

        row.Type("320");
        row.Leave();
        Assert.That(row.Keys, Is.EqualTo(new[] { (1.0, 200f), (3.0, 320f), (3.5, 400f), (5.0, 600f) }));

        row.MoveTo(4);
        Assert.That(row.Model.EditingKeyFrame.Value, Is.Null);
        moved.KeyTime.Value = MediaTime.FromSeconds(4);
        Assert.That(row.Model.EditingKeyFrame.Value, Is.SameAs(moved));
    }

    [AvaloniaTest]
    public void A_drag_between_keyframes_adds_one_in_one_undo_step()
    {
        using var pointerLock = PointerLockScope.Off(TestShell.Configuration.EditorConfig);
        using var row = new KeyedRow<float>(4, 200, 400, 600);
        row.Show();

        Point end = row.Drag(5, 10);
        row.Window.MouseUp(end, MouseButton.Left);
        HeadlessTestHelpers.Render();

        Assert.Multiple(() =>
        {
            Assert.That(row.Keys, Is.EqualTo(new[] { (1.0, 200f), (3.0, 400f), (4.0, 510f), (5.0, 600f) }));
            Assert.That(row.History.UndoCount, Is.EqualTo(1));
        });
        row.History.Undo();
        row.AssertUntouched(undoCount: 0);
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void A_drag_cancelled_or_ended_where_it_began_leaves_no_keyframe(bool escape)
    {
        using var pointerLock = PointerLockScope.Off(TestShell.Configuration.EditorConfig);
        using var row = new KeyedRow<float>(2, 200, 400, 600);
        row.Show();
        string? before = row.Box.Text;

        Point end = escape ? row.Drag(5, 10) : row.Drag(5, 10, 0);
        Assert.That(row.Keys, Has.Length.EqualTo(4), "The drag has added a keyframe.");
        if (escape)
        {
            row.Window.KeyPress(Key.Escape, RawInputModifiers.LeftMouseButton, PhysicalKey.Escape, null);
            row.Window.KeyRelease(Key.Escape, RawInputModifiers.LeftMouseButton, PhysicalKey.Escape, null);
        }

        row.Window.MouseUp(end, MouseButton.Left);
        HeadlessTestHelpers.Render();

        row.AssertUntouched(undoCount: 0);
        Assert.That(row.Box.Text, Is.EqualTo(before));
        row.MoveTo(4);
        Assert.That(row.Box.Text, Is.EqualTo("500"), "The row follows the playhead again.");
    }

    [AvaloniaTest]
    public void A_value_typed_back_to_where_it_began_leaves_no_keyframe()
    {
        using var row = new KeyedRow<float>(2, 200, 400, 600);
        row.Show();
        string before = row.Box.Text!;

        row.Type("9");
        Assert.That(row.Keys, Has.Length.EqualTo(4));
        row.Type(before);
        row.Leave();

        row.AssertUntouched(undoCount: 0);
        row.MoveTo(4);
        Assert.That(row.Box.Text, Is.EqualTo("500"), "The row follows the playhead again.");
    }

    [AvaloniaTest]
    public void An_undo_while_a_value_is_typed_lets_the_row_follow_the_playhead_again()
    {
        using var row = new KeyedRow<float>(2, 200, 400, 600);
        row.Show();
        row.Type("9");
        row.History.Undo();
        row.AssertUntouched(undoCount: 0);

        row.MoveTo(4);
        Assert.That(((NumberEditor<float>)row.Control).Value, Is.EqualTo(500));
        row.Leave();
        row.AssertUntouched(undoCount: 0);
    }

    [AvaloniaTest]
    [TestCase(2, "32")]
    [TestCase(3, "32")]
    public void What_is_typed_stays_at_the_frame_where_typing_began(double playhead, string firstKeys)
    {
        using var row = new KeyedRow<float>(playhead, 200, 400, 600);
        row.Show();

        row.Type(firstKeys);
        row.MoveTo(4);
        Assert.That(row.Box.Text, Is.EqualTo(firstKeys), "The row shows what is typed while the playhead moves.");
        row.Window.KeyTextInput("0");
        row.Leave();

        Assert.Multiple(() =>
        {
            Assert.That(
                row.Keys,
                Is.EqualTo(
                    playhead == 2
                        ? new[] { (1.0, 200f), (2.0, 320f), (3.0, 400f), (5.0, 600f) }
                        : [(1.0, 200f), (3.0, 320f), (5.0, 600f)]
                )
            );
            Assert.That(row.History.UndoCount, Is.EqualTo(1));
            Assert.That(row.Box.Text, Is.EqualTo(playhead == 2 ? "500" : "460"), "The row follows the playhead again.");
        });
    }

    [AvaloniaTest]
    [TestCase(null)]
    [TestCase("Value + 50")]
    public void Leaving_a_box_in_which_nothing_was_typed_writes_nothing_though_the_playhead_moved(string? expression)
    {
        using var row = new KeyedRow<float>(2, 200, 400, 600);
        if (expression != null)
            row.Owner.Value.Expression = new StringExpression<float>(expression);
        row.History.Commit();
        int undoCount = row.History.UndoCount;
        row.Show();

        row.Box.Focus();
        HeadlessTestHelpers.Render();
        row.MoveTo(4);
        Assert.That(row.Box.Text, Is.EqualTo("500"), "A focused box shows the value below an expression.");
        row.Leave();

        row.AssertUntouched(undoCount);
        Assert.That(row.Box.Text, Is.EqualTo(expression == null ? "500" : "550"));
    }

    [AvaloniaTest]
    [TestCase(null)]
    [TestCase("new Point(Value.X + 50, Value.Y)")]
    public void Leaving_a_component_box_in_which_nothing_was_typed_writes_nothing_though_the_playhead_moved(
        string? expression
    )
    {
        using var row = new KeyedRow<Graphics.Point>(2, new(0, 0), new(100, 200), new(200, 400));
        if (expression != null)
            row.Owner.Value.Expression = new StringExpression<Graphics.Point>(expression);
        row.History.Commit();
        int undoCount = row.History.UndoCount;
        row.Show();

        row.Box.Focus();
        HeadlessTestHelpers.Render();
        row.MoveTo(4);
        row.Leave();

        row.AssertUntouched(undoCount);
        Assert.That(row.Boxes.Select(box => box.Text), Is.EqualTo(new[] { expression == null ? "150" : "200", "300" }));
    }

    // As during playback, which changes the text of the box that a click has selected.
    [AvaloniaTest]
    public void What_is_typed_replaces_a_selected_value_that_changed_with_the_playhead()
    {
        using var number = new KeyedRow<float>(4, 200, 400, 600);
        number.Show();
        TypeOverMovingValue(number);
        Assert.That(number.Keys[1], Is.EqualTo((2.0, 9f)));

        using var point = new KeyedRow<Graphics.Point>(4, new(0, 0), new(100, 200), new(200, 400));
        point.Show();
        TypeOverMovingValue(point);
        Assert.That(point.Keys[1].Item2.X, Is.EqualTo(9));

        static void TypeOverMovingValue<T>(KeyedRow<T> row)
        {
            row.Box.Focus();
            row.Box.SelectAll();
            int length = row.Box.Text!.Length;
            row.MoveTo(2);
            Assert.That(row.Box.Text, Has.Length.GreaterThan(length));
            row.Window.KeyTextInput("9");
            row.Leave();
        }
    }

    [AvaloniaTest]
    public void Text_that_does_not_parse_ends_the_edit_with_the_value_typed_before()
    {
        using var row = new KeyedRow<float>(2, 200, 400, 600);
        row.Show();

        row.Type("320");
        row.Window.KeyTextInput("x");
        row.Leave();

        Assert.That(row.Keys, Is.EqualTo(new[] { (1.0, 200f), (2.0, 320f), (3.0, 400f), (5.0, 600f) }));
        Assert.That(row.History.UndoCount, Is.EqualTo(1));
        row.MoveTo(4);
        Assert.That(((NumberEditor<float>)row.Control).Value, Is.EqualTo(500), "The row follows the playhead again.");
    }

    [AvaloniaTest]
    public void Typing_one_component_of_a_point_keeps_the_other_as_the_keyframes_make_it()
    {
        using var row = new KeyedRow<Graphics.Point>(4, new(0, 0), new(100, 200), new(200, 400));
        row.Show();
        Assert.That(row.Boxes.Select(box => box.Text), Is.EqualTo(new[] { "150", "300" }));

        row.Type("10");
        row.Leave();
        Assert.That(row.Keys[2], Is.EqualTo((4.0, new Graphics.Point(10, 300))));
        Assert.That(row.History.UndoCount, Is.EqualTo(1));
        row.History.Undo();
        row.AssertUntouched(undoCount: 0);
    }

    // Between two texts the keyframes make the next one, so that is what typing changes. One of its own would show on the frames
    // before the playhead only.
    [AvaloniaTest]
    public void A_text_box_follows_the_playhead_and_changes_the_next_keyframe_only_for_what_is_typed()
    {
        using var row = new KeyedRow<string?>(2, "a", "b", "c");
        row.Show();
        row.Box.Focus();
        row.MoveTo(4);
        Assert.That(row.Box.Text, Is.EqualTo("c"));
        row.MoveTo(2);
        Assert.That(row.Box.Text, Is.EqualTo("b"));
        row.Leave();
        row.AssertUntouched(undoCount: 0);

        row.Type("x");
        row.Type("b");
        row.Leave();
        row.AssertUntouched(undoCount: 0);

        row.Type("x");
        row.MoveTo(4);
        row.Leave();
        Assert.That(row.Keys, Is.EqualTo(new[] { (1.0, "a"), (3.0, "x"), (5.0, "c") }));
        Assert.That(row.Box.Text, Is.EqualTo("c"), "The row follows the playhead again.");
        row.History.Undo();
        row.AssertUntouched(undoCount: 0);
    }

    [AvaloniaTest]
    public void A_text_box_shows_the_text_that_holds_up_to_a_keyframe_without_one()
    {
        using var row = new KeyedRow<string?>(2, "a", null);
        row.Show();
        Assert.That((row.Box.Text, row.Animation.Interpolate(MediaTime.FromSeconds(2))), Is.EqualTo(("a", "a")));
        row.Type("x");
        row.Leave();
        Assert.That(row.Keys, Is.EqualTo(new[] { (1.0, "x"), (3.0, null) }));
    }

    [AvaloniaTest]
    public void An_edit_between_keyframes_leaves_what_holds_holding_and_what_is_smooth_smooth()
    {
        foreach (Easing easing in new Easing[] { new HoldEasing(), new CubicEaseInOut() })
        {
            using var row = new KeyedRow<float>(2, 200, 400);
            row.Animation.KeyFrames[1].Easing.Value = easing;
            row.Show();
            row.Type("320");
            row.Leave();
            Assert.Multiple(() =>
            {
                Assert.That(row.Keys, Is.EqualTo(new[] { (1.0, 200f), (2.0, 320f), (3.0, 400f) }));
                Assert.That(
                    row.Animation.KeyFrames.Skip(1).Select(key => key.Easing.Value.GetType()),
                    Is.All.EqualTo(easing.GetType())
                );
            });
        }
    }

    // As while the preview plays.
    [AvaloniaTest]
    public void A_minus_typed_first_stays_while_the_value_follows_the_playhead()
    {
        using var number = new KeyedRow<float>(2, 200, 400, 600);
        using var point = new KeyedRow<Vector2>(2, new Vector2(200, 1), new Vector2(400, 2), new Vector2(600, 3));
        Type(number, () => number.Model.GetEditingValue());
        Type(point, () => point.Model.GetEditingValue().X);

        static void Type<T>(KeyedRow<T> row, Func<float> read)
        {
            row.Show();
            row.Type("-");
            row.MoveTo(2.5);
            row.Window.KeyTextInput("5");
            Assert.That((row.Box.Text, read()), Is.EqualTo(("-5", -5f)));
            row.Leave();
        }
    }

    [AvaloniaTest]
    public void An_edit_after_an_unfinished_one_starts_at_the_value_of_that_time()
    {
        using var row = new KeyedRow<float>(2, 200, 400, 600);
        var confirmed = new List<(float, float)>();
        row.Control.AddHandler(PropertyEditor.ValueConfirmedEvent, (_, e) =>
        {
            if (e is PropertyEditorValueChangedEventArgs<float> args)
                confirmed.Add((args.OldValue, args.NewValue));
        });
        row.Show();
        row.Type("-");
        row.MoveTo(4);
        row.Leave();
        row.Type("7");
        row.Leave();
        Assert.That(confirmed, Is.EqualTo(new[] { (500f, 7f) }));
    }

    [AvaloniaTest]
    public void A_clicked_check_box_adds_a_keyframe()
    {
        using var row = new KeyedRow<bool>(2, false, true, false);
        row.Show();
        CheckBox box = row.Control.GetVisualDescendants().OfType<CheckBox>().Single();
        Assert.That(box.IsChecked, Is.False);

        HeadlessTestHelpers.Click(box);
        HeadlessTestHelpers.Render();

        Assert.That(row.Keys, Is.EqualTo(new[] { (1.0, false), (2.0, true), (3.0, true), (5.0, false) }));
        Assert.That(row.History.UndoCount, Is.EqualTo(1));
        row.History.Undo();
        row.AssertUntouched(undoCount: 0);
    }

    // With a live preview the picker writes each color, so closing it with the color it opened with takes the keyframe back.
    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public void A_color_picker_closed_without_another_color_leaves_no_keyframe(bool live)
    {
        using var row = new KeyedRow<Color>(2, Colors.Red, Colors.Blue, Colors.Lime);
        ((ColorEditorViewModel)row.Model).IsLivePreviewEnabled.Value = live;
        row.Show();
        ColorEditor editor = row.Control.GetVisualDescendants().OfType<ColorEditor>().Single();
        AvaColor before = editor.Value;
        (SimpleColorPickerFlyoutPresenter presenter, SimpleColorPicker picker) = OpenColorPicker(row);

        picker.Color = Avalonia.Media.Colors.Teal;
        Assert.That(row.Keys, Has.Length.EqualTo(live ? 4 : 3));
        if (live)
            picker.Color = before;
        HeadlessTestHelpers.Click(
            presenter
                .GetVisualDescendants()
                .OfType<Button>()
                .Single(button => button.Name == (live ? "CloseButton" : "DismissButton"))
        );
        HeadlessTestHelpers.Render(3);

        row.AssertUntouched(undoCount: 0);
        Assert.That(editor.Value, Is.EqualTo(before));
        row.MoveTo(3);
        Assert.That(editor.Value, Is.EqualTo(Colors.Blue.ToAvaColor()), "The row follows the playhead again.");
    }

    [AvaloniaTest]
    public void A_picked_color_goes_to_the_frame_where_picking_began_in_one_undo_step()
    {
        using var row = new KeyedRow<Color>(2, Colors.Red, Colors.Blue, Colors.Lime);
        row.Show();
        (SimpleColorPickerFlyoutPresenter presenter, SimpleColorPicker picker) = OpenColorPicker(row);

        picker.Color = Avalonia.Media.Colors.Teal;
        row.MoveTo(4);
        picker.Color = Avalonia.Media.Colors.Orange;
        HeadlessTestHelpers.Click(
            presenter.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "CloseButton")
        );
        HeadlessTestHelpers.Render(3);

        Assert.That(
            row.Keys,
            Is.EqualTo(new[] { (1.0, Colors.Red), (2.0, Colors.Orange), (3.0, Colors.Blue), (5.0, Colors.Lime) })
        );
        Assert.That(row.History.UndoCount, Is.EqualTo(1));
        row.History.Undo();
        row.AssertUntouched(undoCount: 0);
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void A_dismissed_font_picker_leaves_the_keyframes_alone(bool previews)
    {
        FontFamily[] fonts = [.. TestShell.FontManager.FontFamilies.Take(3)];
        Assume.That(fonts, Has.Length.EqualTo(3));
        using var row = new KeyedRow<FontFamily?>(2, fonts[0], fonts[1], fonts[0]);
        row.Show();
        var editor = (FontFamilyEditor)row.Control;
        editor
            .GetVisualDescendants()
            .OfType<DropDownButton>()
            .Single(button => button.Name == "PART_InnerButton")
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        HeadlessTestHelpers.Render(3);

        if (previews)
        {
            row.Window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
            HeadlessTestHelpers.Render();
            Assert.That(
                (row.Keys.Length, row.Keys[1].Item2),
                Is.Not.EqualTo((3, fonts[1])),
                "The highlighted font is previewed."
            );
        }

        row.MoveTo(4);
        row.Window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        HeadlessTestHelpers.Settle();
        HeadlessTestHelpers.Render(3);

        row.AssertUntouched(undoCount: 0);
        Assert.That(editor.Value, Is.EqualTo(fonts[0]), "The row follows the playhead again.");
    }

    [AvaloniaTest]
    public void Removing_the_only_keyframe_ends_the_animation_with_its_value()
    {
        using var row = new KeyedRow<float>(1, 200);
        row.Owner.Value.Value = 10;
        row.History.Commit();
        row.History.Clear();

        row.Model.RemoveKeyFrame(row.Time.Value);

        Assert.Multiple(() =>
        {
            Assert.That(row.Owner.Value.GetKeyFrameAnimation(), Is.Null);
            Assert.That(row.Owner.Value.Value, Is.EqualTo(200));
            Assert.That(((NumberEditor<float>)row.Control).Value, Is.EqualTo(200));
            Assert.That(row.Model.HasAnimation.Value, Is.False);
            Assert.That(row.History.UndoCount, Is.EqualTo(1));
        });

        row.History.Undo();
        Assert.Multiple(() =>
        {
            Assert.That(row.Owner.Value.GetKeyFrameAnimation(), Is.SameAs(row.Animation));
            Assert.That(row.Keys, Is.EqualTo(new[] { (1.0, 200f) }));
            Assert.That(row.Owner.Value.Value, Is.EqualTo(10));
        });
        row.History.Redo();
        Assert.That(row.Owner.Value.GetKeyFrameAnimation(), Is.Null);
        Assert.That(row.Owner.Value.Value, Is.EqualTo(200));
    }

    [AvaloniaTest]
    public void Removing_one_of_several_keyframes_keeps_the_animation()
    {
        using var row = new KeyedRow<float>(3, 200, 400);
        row.Model.RemoveKeyFrame(row.Time.Value);
        Assert.That(row.Owner.Value.GetKeyFrameAnimation(), Is.SameAs(row.Animation));
        Assert.That(row.Keys, Is.EqualTo(new[] { (1.0, 200f) }));
    }

    private static (SimpleColorPickerFlyoutPresenter Presenter, SimpleColorPicker Picker) OpenColorPicker(
        KeyedRow<Color> row
    )
    {
        row.Control.GetVisualDescendants()
            .OfType<Button>()
            .Single(button => button.Name == "PART_ColorPickerButton")
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        HeadlessTestHelpers.Render(3);
        SimpleColorPickerFlyoutPresenter presenter = row
            .Window.OpenedPopups.Select(popup => popup.Child)
            .OfType<SimpleColorPickerFlyoutPresenter>()
            .Single();
        return (presenter, presenter.GetVisualDescendants().OfType<SimpleColorPicker>().Single());
    }

    // The row of a property of an object that lies from 5 to 15 seconds, with keyframes at 1, 3 and 5 seconds into it. The
    // second one has a spline easing, which a keyframe added before it splits.
    private sealed class KeyedRow<T> : IDisposable
    {
        private readonly PropertyEditorTestHost.HistoryScope _history;
        private readonly (double, T)[] _keys;
        private readonly Easing[] _easingCopies;
        private ControlHost? _host;

        public KeyedRow(double playhead, params T[] values)
        {
            ((IModifiableHierarchical)new ComponentTestRoot()).AddChild(Owner);
            Owner.IsTimeAnchor.Value = true;
            Owner.TimeRange.Value = new TimeRange(MediaTime.FromSeconds(5), MediaTime.FromSeconds(10));
            for (int i = 0; i < values.Length; i++)
            {
                Animation.KeyFrames.Add(
                    new KeyFrame<T>
                    {
                        KeyTime = { Value = MediaTime.FromSeconds(1 + i * 2) },
                        Value = { Value = values[i] },
                        Easing = { Value = i == 1 ? new SplineEasing(0.3f, 0.1f, 0.6f, 0.9f) : new LinearEasing() },
                    }
                );
            }

            Owner.Value.SetKeyFrameAnimation(Animation);
            _keys = Keys;
            Easings = [.. Animation.KeyFrames.Select(key => key.Easing.Value)];
            _easingCopies = [.. Easings.Select(easing => easing.Copy())];
            _history = new PropertyEditorTestHost.HistoryScope(Owner);
            Time = new ReactivePropertySlim<MediaTime>(MediaTime.FromSeconds(5 + playhead));
            var clock = new Mock<IEditorClock>();
            clock.SetupGet(x => x.CurrentTime).Returns(Time);
            (PropertyEditorViewModel model, Control) = PropertyEditorTestHost.CreateControl(
                PropertyAdapterFactory.CreateAdapter(Owner.Value, Owner)
            );
            Model = (PropertyEditorViewModel<T>)model;
            Model.Accept(
                new PropertyEditorTestHost.ServiceVisitor(
                    (typeof(HistoryManager), History),
                    (typeof(IEditorClock), clock.Object)
                )
            );
        }

        public ComponentTestObject<T> Owner { get; } = new();

        public KeyFrameAnimation<T> Animation { get; } = new();

        // The easings the keyframes began with.
        public Easing[] Easings { get; }

        public ReactivePropertySlim<MediaTime> Time { get; }

        public PropertyEditorViewModel<T> Model { get; }

        public Control Control { get; }

        public HistoryManager History => _history.History;

        public Window Window => _host!.Window;

        public TextBox[] Boxes =>
            [
                .. Control
                    .GetVisualDescendants()
                    .OfType<TextBox>()
                    .Where(box =>
                        box.IsEffectivelyVisible && box.Name?.StartsWith("PART_Inner", StringComparison.Ordinal) == true
                    ),
            ];

        public TextBox Box => Boxes[0];

        public (double, T)[] Keys =>
            [.. Animation.KeyFrames.Select(key => (key.KeyTime.Value.ToSeconds(), ((KeyFrame<T>)key).Value.Value!))];

        public void Show()
        {
            _host = new ControlHost(new Border { Focusable = true, Child = Control }, width: 500, height: 600);
            HeadlessTestHelpers.Render(3);
        }

        public void MoveTo(double playhead)
        {
            Time.Value = MediaTime.FromSeconds(5 + playhead);
            HeadlessTestHelpers.Render();
        }

        public void Type(string text)
        {
            Box.Focus();
            Box.SelectAll();
            Window.KeyTextInput(text);
            HeadlessTestHelpers.Render();
        }

        public void Leave()
        {
            ((Border)Window.Content!).Focus();
            HeadlessTestHelpers.Render();
        }

        // Presses on the box, passes the threshold of a drag and moves on to each distance from there.
        public Point Drag(params int[] distances)
        {
            Visual slider = Control.GetVisualDescendants().OfType<ValueSliderField>().Single();
            Point press = HeadlessTestHelpers.Center(slider, Window);
            TimelineTestHost.WaitForHitTest(Window, slider, press);
            Window.MouseMove(press);
            Window.MouseDown(press, MouseButton.Left);
            Point start = press + new Point(4, 0);
            Window.MouseMove(start, RawInputModifiers.LeftMouseButton);
            Point at = start;
            foreach (int distance in distances)
            {
                at = start + new Point(distance, 0);
                Window.MouseMove(at, RawInputModifiers.LeftMouseButton);
            }

            return at;
        }

        // The keyframes and the easing objects are those the row was made with, and the history knows of no other change.
        public void AssertUntouched(int undoCount)
        {
            Assert.Multiple(() =>
            {
                Assert.That(Keys, Is.EqualTo(_keys));
                for (int i = 0; i < Easings.Length; i++)
                {
                    Assert.That(
                        Animation.KeyFrames[i].Easing.Value,
                        Is.SameAs(Easings[i]),
                        $"The easing of keyframe {i}."
                    );
                    Assert.That(Easings[i].ValuesEqual(_easingCopies[i]), Is.True, $"The curve of keyframe {i}.");
                }

                Assert.That(History.UndoCount, Is.EqualTo(undoCount));
                Assert.That(History.HasPendingOperations, Is.False);
            });
        }

        public void Dispose()
        {
            _host?.Dispose();
            Model.Dispose();
            Time.Dispose();
            _history.Dispose();
        }
    }
}
