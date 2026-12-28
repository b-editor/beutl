using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Controls.Styling;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;
using SkiaSharp;

namespace Beutl.HeadlessUITests;

// A button is as high as the font makes its text, which is more than the 32 px of a field. A field beside it has to be
// as high, in every language.
[TestFixture]
public sealed class FieldHeightTests
{
    private const string Text = "適用";

    private static readonly Dictionary<string, Func<Control>> s_fields = new()
    {
        ["ComboBox"] = () => new ComboBox { ItemsSource = new[] { Text }, SelectedIndex = 0 },
        ["ComboBox with a placeholder"] = () => new ComboBox { PlaceholderText = Text },
        ["Editable ComboBox"] = () => new ComboBox { IsEditable = true, Text = Text },
        ["AutoCompleteBox"] = () => new AutoCompleteBox { Text = Text },
        ["FAComboBox"] = () => new FAComboBox { ItemsSource = new[] { Text }, SelectedIndex = 0 },
        ["FANumberBox"] = () => new FANumberBox { Value = 1 },
        ["TextBox"] = () => new TextBox { Text = Text },
        ["NumericUpDown"] = () => new NumericUpDown { Value = 1 },
        ["Segmented TabStrip"] = () => new TabStrip
        {
            [!StyledElement.ThemeProperty] = new DynamicResourceExtension("SegmentedTabStrip"),
            Items = { new TabStripItem { Content = Text }, new TabStripItem { Content = Text } },
        },
    };

    private static readonly Dictionary<string, Func<ContentControl>> s_buttons = new()
    {
        ["Button"] = () => new Button(),
        ["RepeatButton"] = () => new RepeatButton(),
        ["ToggleButton"] = () => new ToggleButton(),
        ["DropDownButton"] = () => new DropDownButton(),
        ["SplitButton"] = () => new SplitButton(),
    };

    private static IEnumerable<string> Fields => s_fields.Keys;

    private static IEnumerable<string> Buttons => s_buttons.Keys;

    [AvaloniaTest]
    public void A_field_is_as_high_as_the_button_beside_it(
        [ValueSource(nameof(Fields))] string field, [Values("en", "ja", "zh-Hans")] string culture)
    {
        Control box = s_fields[field]();
        var button = new Button { Content = Text };
        using ControlHost host = ShowRow(box, button, culture);

        Assert.That(button.Bounds.Height, Is.GreaterThan(32), "The font makes the button higher than a field.");
        Assert.That((box.Bounds.Top, box.Bounds.Bottom), Is.EqualTo((button.Bounds.Top, button.Bounds.Bottom)));
    }

    // Neither has a border to see, so the edges of the fills are what one sees of their height.
    [AvaloniaTest]
    public void The_fill_of_a_field_is_as_high_as_that_of_the_button_beside_it([ValueSource(nameof(Fields))] string field)
        => AssertFillsAreAsHigh(s_fields[field](), new Button { Content = Text });

    [AvaloniaTest]
    public void The_fill_of_a_button_is_as_high_as_that_of_the_field_beside_it([ValueSource(nameof(Buttons))] string kind)
    {
        ContentControl button = s_buttons[kind]();
        button.Content = Text;
        AssertFillsAreAsHigh(new TextBox { Text = Text }, button);
    }

    [AvaloniaTest]
    public void The_placeholder_of_a_combo_box_stands_where_its_selected_item_does()
    {
        var selected = new ComboBox { ItemsSource = new[] { Text }, SelectedIndex = 0 };
        var placeholder = new ComboBox { PlaceholderText = Text };
        using (ShowRow(selected, new Button { Content = Text }, "ja"))
        using (ShowRow(placeholder, new Button { Content = Text }, "ja"))
        {
            Assert.That(TextOf(placeholder), Is.EqualTo(TextOf(selected)));
        }

        static (double Top, double Height) TextOf(ComboBox box)
        {
            TextBlock text = box.GetVisualDescendants().OfType<TextBlock>().Single(block => block.IsEffectivelyVisible && block.Text == Text);
            return (text.TranslatePoint(default, box)!.Value.Y, text.Bounds.Height);
        }
    }

    // The row is much higher than the field, which stays in its middle.
    [AvaloniaTest]
    public void A_combo_box_does_not_fill_a_row_of_the_settings()
    {
        var box = new ComboBox { ItemsSource = new[] { Text }, SelectedIndex = 0 };
        var item = new OptionsDisplayItem { Header = Text, Description = $"{Text}\n{Text}\n{Text}", ActionButton = box };
        using var host = new ControlHost(item, 600, 200);
        HeadlessTestHelpers.Render(2);

        Assert.That(item.Bounds.Height, Is.GreaterThan(64));
        Assert.That(box.Bounds.Height, Is.EqualTo(32));
    }

    private static void AssertFillsAreAsHigh(Control box, Control button)
    {
        const int Scale = 3;
        using ControlHost host = ShowRow(box, button, "ja");
        host.Window.SetRenderScaling(Scale);
        HeadlessTestHelpers.Render(2);
        using WriteableBitmap frame = host.Window.CaptureRenderedFrame()!;
        using var stream = new MemoryStream();
        frame.Save(stream, PngBitmapEncoderOptions.Default);
        using SKBitmap picture = SKBitmap.Decode(stream.ToArray());

        Assert.That(FillOf(box), Is.EqualTo(FillOf(button)));

        // The first and the last row of pixels that differ from the window, between the corner and the text.
        (int Top, int Bottom) FillOf(Control control)
        {
            int x = (int)((control.TranslatePoint(default, host.Window)!.Value.X + 9) * Scale);
            SKColor ground = picture.GetPixel(0, picture.Height - 1);
            int[] rows = [.. Enumerable.Range(0, picture.Height).Where(y => picture.GetPixel(x, y) != ground)];
            return (rows[0], rows[^1]);
        }
    }

    private static ControlHost ShowRow(Control box, Control button, string culture)
    {
        Grid.SetColumn(button, 1);
        var host = new ControlHost(new Window
        {
            Width = 400,
            Height = 100,
            FontFamily = UiFonts.GetFontFamily(CultureInfo.GetCultureInfo(culture)),
            Content = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                ColumnSpacing = 8,
                VerticalAlignment = VerticalAlignment.Top,
                Children = { box, button },
            },
        });
        HeadlessTestHelpers.Render(2);
        return host;
    }
}
