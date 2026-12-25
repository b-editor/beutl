using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Language;
using Beutl.Testing.Headless;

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
    public void A_file_that_is_gone_is_marked_in_its_field()
    {
        var gone = new FileInfo(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.png"));
        var editor = new StorageFileEditor { Header = "File", Value = gone };
        using var host = new FieldHost(editor, 300);
        Button button = editor.GetVisualDescendants().OfType<Button>().Single(part => part.Name == "PART_Button");
        Assert.That((DataValidationErrors.GetHasErrors(editor), ToolTip.GetTip(button)),
            Is.EqualTo((true, (object)$"{MessageStrings.FileDoesNotExist}\n{gone.FullName}")));

        editor.Value = new FileInfo(typeof(PropertyFieldTests).Assembly.Location);
        HeadlessTestHelpers.Render(2);
        Assert.That((DataValidationErrors.GetHasErrors(editor), ToolTip.GetTip(button)), Is.EqualTo((false, (object)editor.Value.FullName)));
    }

    private static TextBox[] Boxes(Control field) => [.. field.GetVisualDescendants().OfType<TextBox>()];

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
