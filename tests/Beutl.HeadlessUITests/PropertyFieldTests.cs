using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Language;
using Beutl.Testing.Headless;
using FluentAvalonia.Styling;

namespace Beutl.HeadlessUITests;

// The field style of the property editors: a box with the name inside it, at its start, and the value at its end.
[TestFixture]
public sealed class PropertyFieldTests
{
    [AvaloniaTest]
    public void A_name_without_the_room_is_cut_before_the_value_and_starts_the_tooltip()
    {
        var editor = new NumberEditor<float> { Header = "A long name of a number", Description = "What it is.", Value = 1234.5f };
        using var host = new FieldHost(editor, 130);
        TextPresenter value = editor.GetVisualDescendants().OfType<TextPresenter>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(editor.IsNameCut, Is.True);
            Assert.That(editor.HeaderTooltip, Is.EqualTo("A long name of a number\nWhat it is."));
            Assert.That(value.Bounds.Width, Is.GreaterThanOrEqualTo(value.TextLayout.Width));
        });

        host.Window.Width = 400;
        HeadlessTestHelpers.Render(3);
        Assert.Multiple(() =>
        {
            Assert.That(editor.IsNameCut, Is.False);
            Assert.That(editor.HeaderTooltip, Is.EqualTo("What it is."));
        });
    }

    [AvaloniaTest]
    public void A_name_before_several_numbers_is_cut_and_starts_the_tooltip_too()
    {
        var editor = new Vector2Editor<float> { Header = "A long name of two numbers", Description = "What it is.", FirstValue = 123, SecondValue = 456 };
        using var host = new FieldHost(editor, 150);
        Assert.That((editor.IsNameCut, editor.HeaderTooltip), Is.EqualTo((true, "A long name of two numbers\nWhat it is.")));

        host.Window.Width = 400;
        HeadlessTestHelpers.Render(3);
        Assert.That((editor.IsNameCut, editor.HeaderTooltip), Is.EqualTo((false, "What it is.")));
    }

    // In a narrow field the letters are before the numbers, and in a wide one in a line above them.
    [AvaloniaTest]
    public void Four_numbers_have_their_letters_again_after_the_field_was_narrow()
    {
        var editor = new Vector4Editor<float>
        {
            Header = "Edges",
            FirstHeader = "L",
            SecondHeader = "T",
            ThirdHeader = "R",
            FourthHeader = "B",
            FirstValue = 1,
            SecondValue = 2,
            ThirdValue = 3,
            FourthValue = 4,
        };
        using var host = new FieldHost(editor, 400);
        Assert.That(ShownLetters(), Is.EqualTo((true, 0)));

        host.Window.Width = 200;
        HeadlessTestHelpers.Render(3);
        Assert.That(ShownLetters(), Is.EqualTo((true, 1)));

        host.Window.Width = 400;
        HeadlessTestHelpers.Render(3);
        Assert.That(ShownLetters(), Is.EqualTo((true, 0)));

        // Whether there is a line for the letters or for the name, and how many letters are between the numbers.
        (bool HasLine, int Inside) ShownLetters()
        {
            VectorLetters[] letters = [.. editor.GetVisualDescendants().OfType<VectorLetters>()];
            return (letters.Any(part => part.Name == "PART_Letters" && part.Bounds.Height > 0),
                letters.Count(part => part.Name != "PART_Letters" && part.IsVisible));
        }
    }

    [AvaloniaTest]
    public void A_text_stands_for_values_that_differ_until_the_field_is_edited()
    {
        var editor = new NumberEditor<float> { Header = "Width", Value = 100 };
        PropertyFieldPanel.SetMixedText(editor, "Mixed");
        using var host = new FieldHost(editor, 200);
        TextBox box = Boxes(editor).Single();
        Assert.That((box.Opacity, IsMixedShown()), Is.EqualTo((0d, true)));

        box.Focus();
        HeadlessTestHelpers.Render(2);
        Assert.That((box.Opacity, IsMixedShown()), Is.EqualTo((1d, false)));

        bool IsMixedShown() => editor.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "Mixed" && text.IsVisible);
    }

    [AvaloniaTest]
    [SetCulture("en-US")]
    public void A_number_has_two_decimals_until_it_is_edited()
    {
        var number = new NumberEditor<float> { Header = "Angle", Value = 12.3456f };
        var point = new Vector2Editor<float> { Header = "Place", FirstValue = 12.3456f, SecondValue = 7 };
        using var host = new FieldHost(new StackPanel { Children = { number, point } }, 400);
        TextBox[] boxes = [.. Boxes(number), .. Boxes(point)];
        Assert.That(boxes.Select(box => box.Text), Is.EqualTo(new[] { "12.35", "12.35", "7" }));

        boxes[0].Focus();
        Assert.That(boxes[0].Text, Is.EqualTo("12.3456"));
        boxes[1].Focus();
        Assert.That(boxes.Select(box => box.Text), Is.EqualTo(new[] { "12.35", "12.3456", "7" }));
        Assert.That((number.Value, point.FirstValue), Is.EqualTo((12.3456f, 12.3456f)), "Showing fewer digits edits nothing.");
    }

    // A shorter text leaves the number beside it the room for its decimals, which change then.
    [AvaloniaTest]
    [SetCulture("en-US")]
    public void What_is_typed_stays_while_the_number_beside_it_gets_more_room()
    {
        var editor = new Vector2Editor<float> { Header = "Place", FirstValue = 853.3333f, SecondValue = 853.3333f };
        using var host = new FieldHost(editor, 240);
        TextBox[] boxes = Boxes(editor);
        // The widest field without the room for the decimals of both.
        while (boxes[1].Text != "853" && host.Window.Width > 100)
        {
            host.Window.Width -= 4;
            HeadlessTestHelpers.Render(2);
        }

        boxes[0].Focus();
        boxes[0].SelectAll();
        foreach (char key in "-20")
        {
            host.Window.KeyTextInput(key.ToString());
            HeadlessTestHelpers.Render(2);
        }

        Assert.That((boxes[0].Text, boxes[1].Text), Is.EqualTo(("-20", "853.33")));
        Assert.That((editor.FirstValue, editor.SecondValue), Is.EqualTo((-20f, 853.3333f)));
    }

    // Every text box of the application takes Enter in a way that goes on to the next control.
    [AvaloniaTest]
    public void Enter_ends_the_edit_of_a_field_and_is_left_to_the_dialog_elsewhere()
    {
        var number = new NumberEditor<float> { Header = "Angle", Value = 1 };
        var point = new Vector2Editor<float> { Header = "Place", FirstValue = 1, SecondValue = 2 };
        var text = new TextBox();
        using var host = new FieldHost(new StackPanel { Children = { number, point, text } }, 400);
        var unhandled = new List<bool>();
        host.Window.AddHandler(InputElement.KeyDownEvent, (_, e) => unhandled.Add(!e.Handled), handledEventsToo: true);
        TextBox?[] stillEdited = [.. new[] { Boxes(number)[0], Boxes(point)[0], text }.Select(box =>
        {
            box.Focus();
            host.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            return host.Window.FocusManager!.GetFocusedElement() as TextBox;
        })];
        Assert.That(stillEdited, Is.EqualTo(new[] { null, null, text }));
        Assert.That(unhandled, Is.EqualTo(new[] { false, false, true }), "A dialog presses its button with an Enter that nothing has taken.");
    }

    [AvaloniaTest]
    public void The_menu_of_a_text_keeps_what_is_selected()
    {
        var editor = new Vector2Editor<float> { Header = "Place", FirstValue = 12, SecondValue = 7 };
        using var host = new FieldHost(editor, 300);
        TextBox box = Boxes(editor)[0];
        Assert.That(box.ContextFlyout, Is.Null, "Over a number at rest the menu of the field opens.");

        box.Focus();
        box.SelectAll();
        FlyoutBase menu = box.ContextFlyout!;
        box.RaiseEvent(new ContextRequestedEventArgs());
        HeadlessTestHelpers.Render(2);
        Assert.That((menu.IsOpen, box.SelectedText), Is.EqualTo((true, "12")));

        menu.Hide();
        HeadlessTestHelpers.Render(2);
        host.Window.FocusManager!.Focus(null);
        Assert.That(box.ContextFlyout, Is.Null);
    }

    [AvaloniaTest]
    [TestCase(true, 120, -10)]
    [TestCase(false, 120, 20)]
    public void The_name_of_a_point_drags_it_in_two_dimensions_and_any_other_name_all_numbers_alike(bool isPoint, float first, float second)
    {
        using PointerLockScope pointer = PointerLockScope.Off(TestShell.Configuration.EditorConfig);
        var editor = new Vector2Editor<float> { Header = "Place", FirstValue = 100, SecondValue = 0, IsPoint = isPoint };
        using var host = new FieldHost(editor, 300);
        var press = new Point(20, 16);
        host.Window.MouseMove(press);
        host.Window.MouseDown(press, MouseButton.Left);
        for (int i = 1; i <= 5; i++)
            host.Window.MouseMove(press + new Point(4 * i, -2 * i), RawInputModifiers.LeftMouseButton);
        host.Window.MouseUp(press + new Point(20, -10), MouseButton.Left);
        Assert.That((editor.FirstValue, editor.SecondValue), Is.EqualTo((first, second)));
    }

    [AvaloniaTest]
    public void A_drag_of_the_name_that_ends_outside_leaves_no_number_lit()
    {
        using PointerLockScope pointer = PointerLockScope.Off(TestShell.Configuration.EditorConfig);
        var editor = new Vector2Editor<float> { Header = "Place", IsPoint = true };
        using var host = new FieldHost(editor, 300);
        var press = new Point(20, 16);
        host.Window.MouseMove(press);
        host.Window.MouseDown(press, MouseButton.Left);
        Assert.That(editor.LitNumbers, Is.EqualTo(0b11));

        host.Window.MouseMove(press + new Point(0, 120), RawInputModifiers.LeftMouseButton);
        host.Window.MouseUp(press + new Point(0, 120), MouseButton.Left);
        Assert.That(editor.LitNumbers, Is.Zero);
    }

    // Its box starts further to the left then, under a pointer that has not moved.
    [AvaloniaTest]
    public void A_number_that_gets_longer_in_a_drag_changes_no_faster()
    {
        using PointerLockScope pointer = PointerLockScope.Off(TestShell.Configuration.EditorConfig);
        var editor = new Vector2Editor<float> { Header = "Place", FirstValue = 0, SecondValue = 99995 };
        using var host = new FieldHost(editor, 300);
        TextBox box = Boxes(editor)[1];
        Point press = box.TranslatePoint(new Point(box.Bounds.Width - 4, box.Bounds.Height / 2), host.Window)!.Value;
        host.Window.MouseMove(press);
        host.Window.MouseDown(press, MouseButton.Left);
        for (int i = 1; i <= 20; i++)
        {
            host.Window.MouseMove(press + new Point(i, 0), RawInputModifiers.LeftMouseButton);
            HeadlessTestHelpers.Render();
        }

        host.Window.MouseUp(press + new Point(20, 0), MouseButton.Left);
        Assert.That(editor.SecondValue, Is.EqualTo(99995 + 20 - 3).Within(1));
    }

    [AvaloniaTest]
    public void A_file_that_is_gone_is_marked_in_its_field()
    {
        var gone = new FileInfo(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.png"));
        var editor = new StorageFileEditor { Header = "File", Description = "What it is.", Value = gone };
        using var host = new FieldHost(editor, 300);
        Assert.That((DataValidationErrors.GetHasErrors(editor), editor.HeaderTooltip),
            Is.EqualTo((true, $"What it is.\n{MessageStrings.FileDoesNotExist}\n{gone.FullName}")));

        editor.Value = new FileInfo(typeof(PropertyFieldTests).Assembly.Location);
        HeadlessTestHelpers.Render(2);
        Assert.That((DataValidationErrors.GetHasErrors(editor), editor.HeaderTooltip), Is.EqualTo((false, $"What it is.\n{editor.Value.FullName}")));
    }

    // A text box has a light fill with dark text there, where a field has no fill.
    [AvaloniaTest]
    public void The_values_of_fields_are_as_readable_as_their_names_in_high_contrast()
    {
        using ThemeVariantScope theme = ThemeVariantScope.Use(FluentAvaloniaTheme.HighContrastTheme);
        var number = new NumberEditor<float> { Header = "Number", Value = 5 };
        var numbers = new Vector2Editor<float> { Header = "Numbers", FirstValue = 5, SecondValue = 6 };
        var panel = new StackPanel { Children = { number, numbers } };
        using var host = new FieldHost(panel, 300);
        TextBox[] values = Boxes(panel);
        Assert.That(values, Has.Length.EqualTo(3));

        Color names = ColorOf(Text(number, "Number").Foreground);
        Color outline = Resource("SystemColorButtonTextColor");
        foreach (TextBox value in values)
        {
            Assert.That(ColorOf(value.Foreground), Is.EqualTo(names), $"{value.Text} at rest");
            host.Window.MouseMove(HeadlessTestHelpers.Center(value, host.Window));
            HeadlessTestHelpers.Render(2);
            Assert.That(ColorOf(value.Foreground), Is.EqualTo(names), $"{value.Text} under the pointer");
        }

        Assert.That(new Control[] { number, numbers }.Select(field => ColorOf(FieldBorder(field).BorderBrush)), Is.All.EqualTo(outline));
        values[0].Focus();
        HeadlessTestHelpers.Render(2);
        Assert.That(ColorOf(FieldBorder(number).BorderBrush), Is.EqualTo(Resource("SystemColorHighlightColor")), "While it is edited.");

        Color Resource(string key) => (Color)number.FindResource(FluentAvaloniaTheme.HighContrastTheme, key)!;
    }

    private static TextBox[] Boxes(Control field) => [.. field.GetVisualDescendants().OfType<TextBox>()];

    private static Border FieldBorder(Control field) => field.GetVisualDescendants().OfType<Border>().First(border => border.Name == "FieldBorder");

    private static TextBlock Text(Control field, string text) => field.GetVisualDescendants().OfType<TextBlock>().Single(block => block.Text == text);

    private static Color ColorOf(IBrush? brush) => ((ISolidColorBrush)brush!).Color;

    // Shows content, with every editor in it as a field, at the top left corner of a window.
    private sealed class FieldHost : IDisposable
    {
        public FieldHost(Control content, double width)
        {
            foreach (PropertyEditor editor in (content as Panel)?.Children.OfType<PropertyEditor>() ?? [(PropertyEditor)content])
                editor.EditorStyle = PropertyEditorStyle.Field;
            content.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top;
            Window = new Window { Content = content, Width = width, Height = 200 };
            Beutl.Controls.ControlConfiguration.SetConfiguration(Window, TestShell.Configuration);
            Window.Show();
            HeadlessTestHelpers.Render(3);
        }

        public Window Window { get; }

        public void Dispose() => Window.Close();
    }
}
