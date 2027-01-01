using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

// A number that meant something else, such as 0 for the size of the scene, is a choice with a name.
public sealed partial class ElementPanelTests
{
    [AvaloniaTest]
    public async Task What_a_diagonal_clipping_keeps_is_on_a_switch()
    {
        var clipping = new DiagonalClipping();
        using Panel_ panel = await Panel_.OpenAsync(() => WithEffect(clipping));
        Assert.That(EffectFields(panel), Is.EqualTo(new[] { GraphicsStrings.Angle, GraphicsStrings.Position, GraphicsStrings.DiagonalClipping_Keep }));

        ChooseWord(panel.Field(clipping.Keep), GraphicsStrings.DiagonalClippingKeep_OutsideBand);
        Assert.Multiple(() =>
        {
            Assert.That(clipping.Keep.Value, Is.EqualTo(DiagonalClippingKeep.OutsideBand));
            Assert.That(clipping.Width.Value, Is.GreaterThan(0), "The band is seen at once.");
            Assert.That(EffectFields(panel), Has.Member(GraphicsStrings.DiagonalClipping_BandWidth));
        });

        panel.History.Undo();
        HeadlessTestHelpers.Render(3);
        Assert.That(EffectFields(panel), Has.No.Member(GraphicsStrings.DiagonalClipping_BandWidth));
    }

    [AvaloniaTest]
    public async Task A_size_of_its_own_starts_as_that_of_the_scene()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new CSharpScriptDrawable());
        var script = (CSharpScriptDrawable)panel.Object;
        Media.PixelSize frame = script.FindRequiredHierarchicalParent<Scene>().FrameSize.Value;
        Assert.That(Sides(), Is.Empty);

        ChooseWord(panel.Field(script.Sizing), GraphicsStrings.DrawableSizing_Custom);
        Assert.Multiple(() =>
        {
            Assert.That(Sides(), Is.EqualTo(new[] { GraphicsStrings.Width, GraphicsStrings.Height }));
            Assert.That((script.Width.Value, script.Height.Value), Is.EqualTo(((float)frame.Width, (float)frame.Height)));
        });

        script.Width.Value = 123;
        ChooseWord(panel.Field(script.Sizing), GraphicsStrings.DrawableSizing_Scene);
        Assert.That(Sides(), Is.Empty);
        ChooseWord(panel.Field(script.Sizing), GraphicsStrings.DrawableSizing_Custom);
        Assert.That(script.Width.Value, Is.EqualTo(123), "It comes back as it was.");

        string[] Sides() => [.. panel.FieldNames(0).Where(name => name == GraphicsStrings.Width || name == GraphicsStrings.Height)];
    }

    [AvaloniaTest]
    public async Task Several_elements_take_the_word_that_the_first_of_them_has()
    {
        using Panel_ panel = await Panel_.OpenAsync(
            () => new CSharpScriptDrawable(), () => new CSharpScriptDrawable { Sizing = { Value = DrawableSizing.Custom } });
        ChooseWord(panel.Field(((CSharpScriptDrawable)panel.Object).Sizing), GraphicsStrings.DrawableSizing_Scene);
        Assert.That(panel.Elements.Select(element => ((CSharpScriptDrawable)element.Objects[0]).Sizing.Value), Is.All.EqualTo(DrawableSizing.Scene));
    }

    [AvaloniaTest]
    public async Task A_frame_rate_is_chosen_typed_or_turned_off()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new DrawableTimeController());
        DrawableTimeController controller = panel.Element.Objects.OfType<DrawableTimeController>().Single();
        var field = panel.View.GetVisualDescendants().OfType<NumberSliderEditor<float>>()
            .Single(field => field.FieldName == GraphicsStrings.DrawableTimeController_FrameRate);
        field.BringIntoView();
        HeadlessTestHelpers.Render(3);
        TextBox box = field.GetVisualDescendants().OfType<TextBox>().First();
        Assert.That((box.Text, field.ShownUnit), Is.EqualTo((Strings.Off, (string?)null)));

        Choose("24 fps");
        Assert.That((controller.FrameRate.Value, box.Text, field.ShownUnit), Is.EqualTo((24f, "24", " fps")));

        panel.Type(field, "10");
        Assert.That(controller.FrameRate.Value, Is.EqualTo(10));

        Choose(Strings.Off);
        Assert.That((controller.FrameRate.Value, box.Text, field.ShownUnit), Is.EqualTo((0f, Strings.Off, (string?)null)));
        panel.History.Undo();
        HeadlessTestHelpers.Render(3);
        Assert.That(box.Text, Is.EqualTo("10"));

        void Choose(string text)
        {
            HeadlessTestHelpers.Click(field.GetVisualDescendants().OfType<ValueListButton<float>>().Single(), ticks: 3);
            HeadlessTestHelpers.Click(OpenList(panel).GetVisualDescendants().OfType<ToggleButton>().Single(row => (string?)row.Content == text), ticks: 3);
        }
    }

    private static void ChooseWord(PropertyEditor field, string word)
    {
        field.BringIntoView();
        HeadlessTestHelpers.Render(3);
        HeadlessTestHelpers.Click(field.GetVisualDescendants().OfType<TabStripItem>().Single(item => (string?)item.Content == word), ticks: 3);
    }
}
