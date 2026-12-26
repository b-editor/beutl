using System.Globalization;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Graphics;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

// A box of a field with several numbers takes a list of them, which a comma can be a part of in more ways than one.
[TestFixture]
public sealed class VectorFieldListTests
{
    [AvaloniaTest]
    [TestCase("en-US", "8, 4", 8, 4)]
    [TestCase("en-US", "1920,1080", 1920, 1080)]
    [TestCase("en-US", "8 4", 8, 4)]
    [TestCase("en-US", "640,360", 640, 360)]
    [TestCase("en-US", "1,080", 1080, 2)]
    [TestCase("en-US", "10,000", 10000, 2)]
    [TestCase("en-US", "1,000,000", 1000000, 2)]
    [TestCase("en-US", "1,920, 1,080", 1920, 1080)]
    [TestCase("en-US", "1,000 + 2", 1002, 2)]
    [TestCase("en-US", "8,", 8, 2)]
    [TestCase("en-US", "1920 / 2", 960, 2)]
    [TestCase("ja-JP", "8、4", 8, 4)]
    [TestCase("de-DE", "8; 4", 8, 4)]
    [TestCase("de-DE", "1,5", 1.5f, 2)]
    [TestCase("de-DE", "1,5, 2,5", 1.5f, 2.5f)]
    public void A_list_fills_the_numbers_and_anything_else_is_one(
        string culture,
        string text,
        float first,
        float second
    )
    {
        CultureInfo previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            // Typed key by key, the text can be a list on its way that it is not in the end.
            foreach (string[] parts in new[] { [text], text.Select(key => key.ToString()).ToArray() })
            {
                var editor = new Vector2Editor<float>
                {
                    Header = "H",
                    EditorStyle = PropertyEditorStyle.Field,
                    FirstValue = 1,
                    SecondValue = 2,
                };
                var window = new Window
                {
                    Content = editor,
                    Width = 400,
                    Height = 100,
                };
                window.Show();
                HeadlessTestHelpers.Render(3);
                TextBox box = editor.GetVisualDescendants().OfType<TextBox>().First();
                box.Focus();
                box.SelectAll();
                foreach (string part in parts)
                    window.KeyTextInput(part);
                (float, float) result = (editor.FirstValue, editor.SecondValue);
                bool hasErrors = DataValidationErrors.GetHasErrors(editor);
                window.Close();
                Assert.That((result, hasErrors), Is.EqualTo(((first, second), false)));
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [AvaloniaTest]
    public void A_list_of_percentages_is_one_value_and_a_list_with_two_units_is_none()
    {
        var editor = new RelativePointEditor
        {
            Header = "H",
            EditorStyle = PropertyEditorStyle.Field,
            Unit = RelativeUnit.Relative,
            FirstValue = 0.1f,
            SecondValue = 0.2f,
        };
        var window = new Window
        {
            Content = editor,
            Width = 400,
            Height = 100,
        };
        window.Show();
        HeadlessTestHelpers.Render(3);
        editor.GetVisualDescendants().OfType<TextBox>().First().Focus();
        editor.GetVisualDescendants().OfType<TextBox>().First().SelectAll();
        foreach (char key in "50%, 25")
            window.KeyTextInput(key.ToString());
        Assert.That(
            (editor.FirstValue, editor.SecondValue, editor.Unit, DataValidationErrors.GetHasErrors(editor)),
            Is.EqualTo((0.5f, 0.2f, RelativeUnit.Relative, true))
        );

        window.KeyTextInput("%");
        Assert.That(
            (editor.FirstValue, editor.SecondValue, editor.Unit, DataValidationErrors.GetHasErrors(editor)),
            Is.EqualTo((0.5f, 0.25f, RelativeUnit.Relative, false))
        );
        window.Close();
    }

    // As the playhead moves on while a list is typed.
    [AvaloniaTest]
    public void A_list_leaves_alone_what_it_does_not_fill()
    {
        var editor = new Vector3Editor<float>
        {
            Header = "H",
            EditorStyle = PropertyEditorStyle.Field,
            FirstValue = 1,
            SecondValue = 2,
            ThirdValue = 3,
        };
        var window = new Window
        {
            Content = editor,
            Width = 400,
            Height = 100,
        };
        window.Show();
        HeadlessTestHelpers.Render(3);
        TextBox box = editor.GetVisualDescendants().OfType<TextBox>().First();
        box.Focus();
        box.SelectAll();
        window.KeyTextInput("7 8");
        editor.ThirdValue = 30;
        window.KeyTextInput("9");
        Assert.That((editor.FirstValue, editor.SecondValue, editor.ThirdValue), Is.EqualTo((7f, 89f, 30f)));
        window.Close();
    }

    [AvaloniaTest]
    public void A_list_typed_into_a_later_number_starts_there_and_stops_at_the_last()
    {
        var editor = new Vector3Editor<float>
        {
            Header = "H",
            EditorStyle = PropertyEditorStyle.Field,
            FirstValue = 1,
            SecondValue = 2,
            ThirdValue = 3,
        };
        var window = new Window
        {
            Content = editor,
            Width = 400,
            Height = 100,
        };
        window.Show();
        HeadlessTestHelpers.Render(3);
        TextBox box = editor.GetVisualDescendants().OfType<TextBox>().ElementAt(1);
        box.Focus();
        box.SelectAll();
        window.KeyTextInput("7 8 9");
        Assert.That((editor.FirstValue, editor.SecondValue, editor.ThirdValue), Is.EqualTo((1f, 7f, 8f)));
        window.Close();
    }
}
