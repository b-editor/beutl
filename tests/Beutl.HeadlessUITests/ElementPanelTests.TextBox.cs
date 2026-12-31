using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Engine.Expressions;
using Beutl.Language;
using Beutl.Media;
using Beutl.Testing.Headless;
using TextBlock = Beutl.Graphics.Shapes.TextBlock;

namespace Beutl.HeadlessUITests;

// The field for the wrapping of a text, and the numbers of its box, which only show while they do something.
public sealed partial class ElementPanelTests
{
    [AvaloniaTest]
    public async Task The_wrapping_of_a_text_brings_the_numbers_it_uses()
    {
        using Panel_ panel = await Panel_.OpenAsync(CreateLongText);
        var text = (TextBlock)panel.Object;
        PixelSize frame = panel.EditorContext.Scene.FrameSize.Value;
        Assert.That(BoxNames(panel), Is.EqualTo(new[] { GraphicsStrings.TextBlock_Wrapping }));

        ChooseWrapping(panel, TextWrapping.Wrap);
        Assert.Multiple(() =>
        {
            Assert.That(BoxNames(panel), Is.EqualTo(new[] { GraphicsStrings.TextBlock_Wrapping, GraphicsStrings.Width }));
            Assert.That(text.BoxWidth.Value, Is.EqualTo(MathF.Round(frame.Width * 0.9f)));
        });

        panel.History.Undo();
        HeadlessTestHelpers.Render(3);
        Assert.Multiple(() =>
        {
            Assert.That(text.Wrapping.Value, Is.EqualTo(TextWrapping.None), "One step takes back the choice and the size.");
            Assert.That(text.BoxWidth.Value, Is.EqualTo(text.BoxWidth.DefaultValue));
            Assert.That(BoxNames(panel), Is.EqualTo(new[] { GraphicsStrings.TextBlock_Wrapping }));
        });

        ChooseWrapping(panel, TextWrapping.ShrinkToLines);
        Assert.That(BoxNames(panel),
            Is.EqualTo(new[] { GraphicsStrings.TextBlock_Wrapping, GraphicsStrings.Width, GraphicsStrings.TextBlock_MaxLines }));
        panel.Type(text.BoxWidth, "640");
        panel.Type(text.MaxLines, "3");

        ChooseWrapping(panel, TextWrapping.ShrinkToBox);
        Assert.Multiple(() =>
        {
            Assert.That(BoxNames(panel),
                Is.EqualTo(new[] { GraphicsStrings.TextBlock_Wrapping, GraphicsStrings.Width, GraphicsStrings.Height }));
            Assert.That(text.BoxWidth.Value, Is.EqualTo(640), "A size that was chosen stays.");
            Assert.That(text.BoxHeight.Value, Is.EqualTo(MathF.Round(frame.Height * 0.3f)));
            Assert.That(text.MaxLines.Value, Is.EqualTo(3));
        });
    }

    [AvaloniaTest]
    public async Task The_lines_of_a_vertical_text_are_as_long_as_its_box_is_high()
    {
        using Panel_ panel = await Panel_.OpenAsync(CreateLongText);
        var text = (TextBlock)panel.Object;
        // As a link to a text that is vertical shows it.
        text.WritingMode.Expression = Expression.Create<WritingMode>("Beutl.Media.WritingMode.VerticalRl");

        ChooseWrapping(panel, TextWrapping.Wrap);
        Assert.Multiple(() =>
        {
            Assert.That(BoxNames(panel), Is.EqualTo(new[] { GraphicsStrings.TextBlock_Wrapping, GraphicsStrings.Height }));
            Assert.That(text.BoxHeight.Value, Is.EqualTo(MathF.Round(panel.EditorContext.Scene.FrameSize.Value.Height * 0.9f)));
            Assert.That(text.BoxWidth.Value, Is.EqualTo(text.BoxWidth.DefaultValue));
        });

        text.WritingMode.Expression = null;
        HeadlessTestHelpers.Render(3);
        Assert.That(BoxNames(panel), Is.EqualTo(new[] { GraphicsStrings.TextBlock_Wrapping, GraphicsStrings.Width }));
    }

    [AvaloniaTest]
    public async Task Several_texts_show_the_numbers_of_the_box_when_they_are_wrapped_alike()
    {
        using Panel_ panel = await Panel_.OpenAsync(CreateLongText, () =>
        {
            TextBlock text = CreateLongText();
            text.Wrapping.Value = TextWrapping.Wrap;
            text.BoxWidth.Value = 500;
            return text;
        });
        Assert.That(BoxNames(panel), Is.EqualTo(new[] { GraphicsStrings.TextBlock_Wrapping }));

        ChooseWrapping(panel, TextWrapping.ShrinkToLines);
        TextBlock[] texts = [.. panel.Elements.Select(element => element.Objects[0]).Cast<TextBlock>()];
        Assert.Multiple(() =>
        {
            Assert.That(BoxNames(panel),
                Is.EqualTo(new[] { GraphicsStrings.TextBlock_Wrapping, GraphicsStrings.Width, GraphicsStrings.TextBlock_MaxLines }));
            Assert.That(texts.Select(text => text.Wrapping.Value), Is.All.EqualTo(TextWrapping.ShrinkToLines));
            Assert.That(texts.Select(text => text.BoxWidth.Value),
                Is.EqualTo(new[] { MathF.Round(panel.EditorContext.Scene.FrameSize.Value.Width * 0.9f), 500 }));
        });
    }

    [AvaloniaTest]
    public async Task The_fields_of_a_text_box_stand_on_the_lines_of_the_panel([Values] TextWrapping wrapping)
    {
        using Panel_ panel = await Panel_.OpenAsync(CreateLongText);
        if (wrapping != TextWrapping.None) ChooseWrapping(panel, wrapping);

        Assert.That(OffTheLines(panel.View), Is.Empty);
        Control choice = panel.Field(((TextBlock)panel.Object).Wrapping);
        Assert.That(choice.Bounds.Width, Is.GreaterThan(panel.Field(((TextBlock)panel.Object).Size).Bounds.Width * 1.8),
            "The choice has a row of its own, above the numbers.");
    }

    private static TextBlock CreateLongText() => new() { Text = { Value = "今日は東京で開かれた新製品の発表会から" } };

    private static void ChooseWrapping(Panel_ panel, TextWrapping wrapping)
    {
        ComboBox choice = panel.Field(((TextBlock)panel.Object).Wrapping).GetVisualDescendants().OfType<ComboBox>().Single();
        choice.SelectedIndex = (int)wrapping;
        HeadlessTestHelpers.Render(4);
        Assert.That(panel.History.HasPendingOperations, Is.False);
    }

    // The fields from the wrapping on, up to what the font has.
    private static string[] BoxNames(Panel_ panel)
        => [.. FieldNames(panel).SkipWhile(name => name != GraphicsStrings.TextBlock_Wrapping)
            .TakeWhile(name => name != GraphicsStrings.TextBlock_FontFeatures && name != GraphicsStrings.TextBlock_FontVariations)];
}
