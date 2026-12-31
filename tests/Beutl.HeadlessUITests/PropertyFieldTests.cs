using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.VisualTree;
using Beutl.Animation.Easings;
using Beutl.Controls.PropertyEditors;
using Beutl.Language;
using Beutl.Media.Mattes;
using Beutl.Testing.Headless;
using FluentAvalonia.Styling;
using FluentIcons.Avalonia.Fluent;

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
    public void A_number_that_gets_longer_is_never_cut_for_a_name_that_is([Values] bool hasSlider)
    {
        NumberEditor<float> editor = hasSlider
            ? new NumberSliderEditor<float> { Maximum = 1000, [!StyledElement.ThemeProperty] = new DynamicResourceExtension("NumberSliderFieldEditorTheme") }
            : new NumberEditor<float>();
        editor.Header = "A long name of a number";
        editor.Value = 100;
        using var host = new FieldHost(editor, 162);
        TextPresenter value = editor.GetVisualDescendants().OfType<TextPresenter>().Single();
        Assert.That(editor.IsNameCut, Is.True);

        foreach (float next in new[] { 16.67f, 916.67f, 5 })
        {
            editor.Value = next;
            HeadlessTestHelpers.Render(3);
            Assert.That(value.GetVisualAncestors().OfType<TextBox>().First().Bounds.Width, Is.GreaterThanOrEqualTo(value.TextLayout.Width), $"{next}");
        }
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

    // More lines leave it beside the first one.
    [AvaloniaTest]
    public void The_button_of_a_text_is_in_the_middle_of_its_only_line([Values("Title", "タイトル")] string text, [Values] bool isCode)
    {
        var button = new Border { Width = 24, Height = 24 };
        var editor = new StringEditor { Header = "Text", Text = text, EditorStyle = PropertyEditorStyle.Field, Classes = { "multiline" }, MenuContent = button };
        editor.Classes.Set("code", isCode);
        using var host = new FieldHost(editor, 300);
        double top = Top();
        Assert.That(top, Is.EqualTo((editor.Bounds.Height - 24) / 2).Within(0.5));

        editor.Text = $"{text}\n{text}\n{text}";
        HeadlessTestHelpers.Render(3);
        Assert.That(Top(), Is.EqualTo(top).Within(3));

        double Top() => button.TranslatePoint(default, editor)!.Value.Y;
    }

    [AvaloniaTest]
    [TestCase("")]
    [TestCase("multiline")]
    [TestCase("multiline named")]
    public void A_text_stands_for_values_that_differ_until_the_field_is_edited(string classes)
    {
        StringEditorBase editor = classes == ""
            ? new NumberEditor<float> { Header = "Width", Value = 100 }
            : new StringEditor { Header = "Name", Text = "Hanako", EditorStyle = PropertyEditorStyle.Field };
        editor.Classes.AddRange(classes.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        PropertyFieldPanel.SetMixedText(editor, "Mixed");
        using var host = new FieldHost(editor, 200);
        TextBox box = Boxes(editor).Single();
        Assert.That((box.Opacity, IsMixedShown()), Is.EqualTo((0d, true)));

        box.Focus();
        HeadlessTestHelpers.Render(2);
        Assert.That((box.Opacity, IsMixedShown()), Is.EqualTo((1d, false)));

        bool IsMixedShown() => editor.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "Mixed" && text.IsVisible);
    }

    // The value of the field is that of the first one, which the others may not have.
    [AvaloniaTest]
    public void A_switch_gives_things_that_differ_the_value_of_the_first_one_too()
    {
        var editor = new BackgroundRemovalAccuracyEditor { Header = "Accuracy", Value = BackgroundRemovalAccuracy.Standard };
        PropertyFieldPanel.SetMixedText(editor, "Mixed");
        var chosen = new List<BackgroundRemovalAccuracy>();
        editor.ValueConfirmed += (_, e) =>
        {
            chosen.Add(((PropertyEditorValueChangedEventArgs<BackgroundRemovalAccuracy>)e).NewValue);
            PropertyFieldPanel.SetMixedText(editor, null);
        };
        using var host = new FieldHost(editor, 300);
        TabStrip words = editor.GetVisualDescendants().OfType<TabStrip>().Single();
        int before = words.SelectedIndex;

        words.SelectedIndex = 0;
        words.SelectedIndex = 1;
        words.SelectedIndex = 1;

        Assert.That(before, Is.EqualTo(-1));
        Assert.That(chosen, Is.EqualTo(new[] { BackgroundRemovalAccuracy.Standard, BackgroundRemovalAccuracy.High }));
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

    [AvaloniaTest]
    public void A_time_has_no_zeros_at_its_end_until_it_is_edited()
    {
        var time = new MediaTimeEditor { Header = "Length", Value = MediaTime.FromSeconds(0.5) };
        using var host = new FieldHost(time, 400);
        TextBox box = Boxes(time).Single();
        Assert.That(box.Text, Is.EqualTo("00:00:00.5"));

        time.Value = MediaTime.FromSeconds(20);
        Assert.That(box.Text, Is.EqualTo("00:00:20"));

        MediaTime frame = MediaTime.FromTimeSpan(new TimeSpan(10_343_667));
        time.Value = frame;
        Assert.That(box.Text, Is.EqualTo("00:00:01.034"));

        box.Focus();
        Assert.That((box.Text, time.Value), Is.EqualTo(("00:00:01.0343667", frame)), "Showing fewer digits edits nothing.");
    }

    [AvaloniaTest]
    public void An_easing_has_its_curve_below_the_field_and_a_long_name_ends_before_the_arrow()
    {
        var item = new EasingItem("An easing with a name that is far too long", null, typeof(LinearEasing));
        var easing = new EasingEditor { Header = "Easing", Items = [item], Value = new LinearEasing() };
        using var host = new FieldHost(easing, 200);
        TextBlock name = Text(easing, item.DisplayName);
        FluentIcon arrow = easing.GetVisualDescendants().OfType<FluentIcon>().Single(icon => icon.Name == "DropDownGlyph");
        EasingCurveEditor curve = easing.GetVisualDescendants().OfType<EasingCurveEditor>().Single();
        Border field = FieldBorder(easing);
        Assert.Multiple(() =>
        {
            Assert.That(Left(name) + name.Bounds.Width, Is.LessThan(Left(arrow)));
            Assert.That(name.TextLayout.TextLines[0].HasCollapsed, Is.True);
            Assert.That((Left(curve), curve.Bounds.Width), Is.EqualTo((Left(field) + 1, field.Bounds.Width - 2)), "Inside the line that high contrast has.");
        });

        double Left(Control control) => control.TranslatePoint(default, host.Window)!.Value.X;
    }

    [AvaloniaTest]
    public void A_choice_that_is_cut_off_is_whole_in_its_tooltip()
    {
        const string name = "A choice with a name that is far too long";
        var choice = new EnumEditor { Header = "Kind", Items = [new EnumItem(name, "What it does.", 0)] };
        var easing = new EasingEditor { Header = "Easing", Items = [new EasingItem(name, null, typeof(LinearEasing))], Value = new LinearEasing() };
        using var host = new FieldHost(new StackPanel { Children = { choice, easing } }, 200);
        Assert.That((ToolTip.GetTip(Text(choice, name)), ToolTip.GetTip(Text(easing, name))), Is.EqualTo(($"{name}\nWhat it does.", name)));

        host.Window.Width = 600;
        HeadlessTestHelpers.Render(3);
        Assert.That((ToolTip.GetTip(Text(choice, name)), ToolTip.GetTip(Text(easing, name))), Is.EqualTo(("What it does.", (string?)null)));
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

    // A line of text that a view binds is a field by itself.
    [AvaloniaTest]
    public void A_named_text_box_is_edited_by_a_press_on_its_name_and_has_its_message_below_that()
    {
        TextBox box = NamedTextBox("Name", "value");
        using var host = new FieldHost(new StackPanel { Children = { box } }, 300);
        Border field = FieldBorder(box);
        TextBlock name = Text(box, "Name");
        Assert.That(AlphaOf(field.BorderBrush), Is.Zero);

        HeadlessTestHelpers.Click(name);
        Assert.Multiple(() =>
        {
            Assert.That(box.IsFocused, Is.True);
            Assert.That(AlphaOf(field.BorderBrush), Is.EqualTo(255), "The box that is being edited has an outline.");
            Assert.That(AutomationProperties.GetName(box), Is.EqualTo("Name"));
        });

        DataValidationErrors.SetErrors(box, ["What is wrong."]);
        HeadlessTestHelpers.Render(2);
        TextBlock message = Text(box, "What is wrong.");
        Assert.Multiple(() =>
        {
            Assert.That(field.Bounds.Height, Is.EqualTo(32));
            Assert.That(message.TranslatePoint(default, field)!.Value.Y, Is.GreaterThan(field.Bounds.Height));
            Assert.That(LeftOf(message), Is.EqualTo(LeftOf(name)).Within(0.5));
        });

        double LeftOf(Control text) => text.TranslatePoint(new Point(text.Margin.Left, 0), box)!.Value.X - text.Margin.Left;
    }

    [AvaloniaTest]
    public void A_choice_that_can_be_typed_too_takes_text_and_opens_its_list_with_the_arrow()
    {
        ComboBox box = EditableChoice("Rate", "30", "24", "30");
        using var host = new FieldHost(new StackPanel { Children = { box } }, 300);
        Border field = FieldBorder(box);
        TextBox input = Boxes(box).Single();
        Assert.That((input.Text, field.Bounds.Height, AlphaOf(field.BorderBrush)), Is.EqualTo(("30", 32d, 0)));

        input.Focus();
        input.SelectAll();
        host.Window.KeyTextInput("25");
        HeadlessTestHelpers.Render(2);
        Assert.That((box.Text, AlphaOf(field.BorderBrush)), Is.EqualTo(("25", 255)));

        HeadlessTestHelpers.Click(box.GetVisualDescendants().OfType<FluentIcon>().Single());
        HeadlessTestHelpers.Render(2);
        Assert.That(box.IsDropDownOpen, Is.True);
        box.SelectedIndex = 0;
        Assert.That(box.Text, Is.EqualTo("24"));

        DataValidationErrors.SetErrors(box, ["What is wrong."]);
        HeadlessTestHelpers.Render(2);
        Assert.That(Text(box, "What is wrong.").IsEffectivelyVisible, Is.True);
        Assert.That(ColorOf(input.Foreground), Is.EqualTo(ColorOf((IBrush)box.FindResource(box.ActualThemeVariant, "ErrorBrush")!)));
    }

    // A text box has a light fill with dark text there, where a field has no fill.
    [AvaloniaTest]
    public void The_values_of_fields_are_as_readable_as_their_names_in_high_contrast()
    {
        using ThemeVariantScope theme = ThemeVariantScope.Use(FluentAvaloniaTheme.HighContrastTheme);
        var number = new NumberEditor<float> { Header = "Number", Value = 5 };
        var numbers = new Vector2Editor<float> { Header = "Numbers", FirstValue = 5, SecondValue = 6 };
        TextBox text = NamedTextBox("Name", "value");
        ComboBox choice = EditableChoice("Rate", "30");
        var panel = new StackPanel { Children = { number, numbers, text, choice } };
        using var host = new FieldHost(panel, 300);
        TextBox[] values = [text, .. Boxes(panel).Except([text])];
        Assert.That(values, Has.Length.EqualTo(5));

        Color names = ColorOf(Text(number, "Number").Foreground);
        Color outline = Resource("SystemColorButtonTextColor");
        foreach (TextBox value in values)
        {
            Assert.That(ColorOf(value.Foreground), Is.EqualTo(names), $"{value.Text} at rest");
            host.Window.MouseMove(HeadlessTestHelpers.Center(value, host.Window));
            HeadlessTestHelpers.Render(2);
            Assert.That(ColorOf(value.Foreground), Is.EqualTo(names), $"{value.Text} under the pointer");
        }

        Assert.That(new Control[] { number, numbers, text, choice }.Select(field => ColorOf(FieldBorder(field).BorderBrush)), Is.All.EqualTo(outline));
        foreach ((TextBox value, Control field) in new (TextBox, Control)[] { (Boxes(number).Single(), number), (text, text), (Boxes(choice).Single(), choice) })
        {
            value.Focus();
            HeadlessTestHelpers.Render(2);
            Assert.That(ColorOf(FieldBorder(field).BorderBrush), Is.EqualTo(Resource("SystemColorHighlightColor")), $"{value.Text} while it is edited");
        }

        Color Resource(string key) => (Color)number.FindResource(FluentAvaloniaTheme.HighContrastTheme, key)!;
    }

    // The text and the font of an element say what they are, those that a person named do not.
    [AvaloniaTest]
    public void A_text_and_a_font_that_a_person_named_show_the_name([Values] bool isNamed)
    {
        var text = new StringEditor { Header = "Text name", Text = "words", Classes = { "multiline" } };
        var font = new FontFamilyEditor { Header = "Font name" };
        foreach (PropertyEditor editor in new PropertyEditor[] { text, font })
            editor.Classes.Set(PropertyEditor.NamedClass, isNamed);
        using var host = new FieldHost(new StackPanel { Children = { text, font } }, 300);

        Assert.Multiple(() =>
        {
            foreach (PropertyEditor editor in new PropertyEditor[] { text, font })
            {
                Assert.That(editor.GetVisualDescendants().OfType<TextBlock>().Any(name => name.Text == editor.Header && name.IsEffectivelyVisible),
                    Is.EqualTo(isNamed), editor.Header);
            }
        });
    }

    [AvaloniaTest]
    public void A_long_text_below_its_name_wraps_and_is_no_name_that_is_cut()
    {
        var text = new StringEditor
        {
            Header = "Text name",
            Text = string.Join(' ', Enumerable.Repeat("words", 12)),
            Classes = { "multiline", PropertyEditor.NamedClass },
        };
        using var host = new FieldHost(text, 200);
        TextPresenter lines = text.GetVisualDescendants().OfType<TextPresenter>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(lines.TextLayout.TextLines.Count, Is.GreaterThan(1));
            Assert.That(Boxes(text).Single().Bounds.Height, Is.GreaterThanOrEqualTo(lines.TextLayout.Height));
            Assert.That(text.IsNameCut, Is.False);
        });
    }

    private static TextBox[] Boxes(Control field) => [.. field.GetVisualDescendants().OfType<TextBox>()];

    private static TextBox NamedTextBox(string name, string text)
        => new() { Tag = name, Text = text, [!StyledElement.ThemeProperty] = new DynamicResourceExtension("PropertyFieldNamedTextBox") };

    private static ComboBox EditableChoice(string name, string text, params string[] items)
        => new()
        {
            IsEditable = true,
            Tag = name,
            ItemsSource = items,
            Text = text,
            [!StyledElement.ThemeProperty] = new DynamicResourceExtension("PropertyFieldEditableComboBox"),
        };

    private static Border FieldBorder(Control field) => field.GetVisualDescendants().OfType<Border>().First(border => border.Name == "FieldBorder");

    private static TextBlock Text(Control field, string text) => field.GetVisualDescendants().OfType<TextBlock>().Single(block => block.Text == text);

    private static Color ColorOf(IBrush? brush) => ((ISolidColorBrush)brush!).Color;

    private static int AlphaOf(IBrush? brush) => ColorOf(brush).A;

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
