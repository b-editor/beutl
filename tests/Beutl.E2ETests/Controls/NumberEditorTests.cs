using System.Globalization;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Beutl.Controls.PropertyEditors;

namespace Beutl.E2ETests.Controls;

[TestFixture]
public class NumberEditorTests
{
    [AvaloniaTest]
    public void Typing_an_integer_updates_value()
    {
        var editor = new NumberEditor<int> { Header = "Count" };
        using var host = new EditorTestHost<NumberEditor<int>>(editor);

        var changed = new List<int>();
        editor.ValueChanged += (_, e) => changed.Add(((PropertyEditorValueChangedEventArgs<int>)e).NewValue);

        TextBox box = host.Require<TextBox>("PART_InnerTextBox");
        host.TypeInto(box, "123");

        Assert.That(editor.Value, Is.EqualTo(123));
        Assert.That(changed[^1], Is.EqualTo(123));
    }

    [AvaloniaTest]
    public void Typing_a_float_updates_value()
    {
        var editor = new NumberEditor<float> { Header = "Scale" };
        using var host = new EditorTestHost<NumberEditor<float>>(editor);

        TextBox box = host.Require<TextBox>("PART_InnerTextBox");
        host.TypeInto(box, 2.5f.ToString(CultureInfo.CurrentCulture));

        Assert.That(editor.Value, Is.EqualTo(2.5f));
    }

    [AvaloniaTest]
    public void Wheel_up_adds_large_change_and_wheel_down_subtracts_it()
    {
        var editor = new NumberEditor<int> { Header = "Count", LargeChange = 10 };
        using var host = new EditorTestHost<NumberEditor<int>>(editor);

        TextBox box = host.Require<TextBox>("PART_InnerTextBox");
        host.TypeInto(box, "5");

        host.WheelOver(box, deltaY: 1);
        Assert.That(editor.Value, Is.EqualTo(15));

        host.WheelOver(box, deltaY: -1);
        Assert.That(editor.Value, Is.EqualTo(5));
    }

    [AvaloniaTest]
    public void Focus_loss_after_an_edit_confirms_with_the_new_value()
    {
        var editor = new NumberEditor<double> { Header = "Value" };
        using var host = new EditorTestHost<NumberEditor<double>>(editor);

        var confirmed = new List<double>();
        editor.ValueConfirmed += (_, e) => confirmed.Add(((PropertyEditorValueChangedEventArgs<double>)e).NewValue);

        TextBox box = host.Require<TextBox>("PART_InnerTextBox");
        host.TypeInto(box, 7.25d.ToString(CultureInfo.CurrentCulture));
        host.MoveFocusToSink();

        Assert.That(confirmed, Is.EqualTo(new[] { 7.25 }));
    }

    // Whoever shows the value took it over with ValueChanged, or waits for it to be confirmed.
    [AvaloniaTest]
    public void Focus_loss_confirms_the_number_that_was_typed_before_the_text_stopped_being_one()
    {
        var editor = new NumberEditor<int> { Header = "Count", Value = 99 };
        using var host = new EditorTestHost<NumberEditor<int>>(editor);
        var confirmed = new List<(int, int)>();
        editor.ValueConfirmed += (_, e) =>
        {
            var args = (PropertyEditorValueChangedEventArgs<int>)e;
            confirmed.Add((args.OldValue, args.NewValue));
        };

        TextBox box = host.Require<TextBox>("PART_InnerTextBox");
        host.TypeInto(box, "50");
        host.Window.KeyTextInput("x");
        host.MoveFocusToSink();

        Assert.Multiple(() =>
        {
            Assert.That(confirmed, Is.EqualTo(new[] { (99, 50) }));
            Assert.That(box.Text, Is.EqualTo("50x"));
            Assert.That(DataValidationErrors.GetHasErrors(box), Is.True);
        });
    }

    [AvaloniaTest]
    public void Non_numeric_text_raises_a_validation_error_and_keeps_value()
    {
        var editor = new NumberEditor<int> { Header = "Count" };
        editor.Value = 99;
        using var host = new EditorTestHost<NumberEditor<int>>(editor);

        TextBox box = host.Require<TextBox>("PART_InnerTextBox");
        host.TypeInto(box, "abc");

        Assert.That(DataValidationErrors.GetHasErrors(box), Is.True);
        Assert.That(editor.Value, Is.EqualTo(99));
    }
}
