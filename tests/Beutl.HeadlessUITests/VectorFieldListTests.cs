using System.Globalization;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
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
    [TestCase("en-US", "1,080", 1080, 2)]
    [TestCase("en-US", "8,", 8, 2)]
    [TestCase("en-US", "1920 / 2", 960, 2)]
    [TestCase("ja-JP", "8、4", 8, 4)]
    [TestCase("de-DE", "8; 4", 8, 4)]
    [TestCase("de-DE", "1,5", 1.5f, 2)]
    [TestCase("de-DE", "1,5, 2,5", 1.5f, 2.5f)]
    public void A_list_fills_the_numbers_and_anything_else_is_one(string culture, string text, float first, float second)
    {
        CultureInfo previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        var editor = new Vector2Editor<float> { Header = "H", EditorStyle = PropertyEditorStyle.Field, FirstValue = 1, SecondValue = 2 };
        var window = new Window { Content = editor, Width = 400, Height = 100 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            TextBox box = editor.GetVisualDescendants().OfType<TextBox>().First();
            box.Focus();
            box.SelectAll();
            window.KeyTextInput(text);
            Assert.Multiple(() =>
            {
                Assert.That((editor.FirstValue, editor.SecondValue), Is.EqualTo((first, second)));
                Assert.That(DataValidationErrors.GetHasErrors(editor), Is.False);
            });
        }
        finally
        {
            window.Close();
            CultureInfo.CurrentCulture = previous;
        }
    }

    [AvaloniaTest]
    public void A_list_typed_into_a_later_number_starts_there_and_stops_at_the_last()
    {
        var editor = new Vector3Editor<float> { Header = "H", EditorStyle = PropertyEditorStyle.Field, FirstValue = 1, SecondValue = 2, ThirdValue = 3 };
        var window = new Window { Content = editor, Width = 400, Height = 100 };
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
