using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.ArrangedProperties.Views;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.PropertyEditors;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Primitives;
using Beutl.Graphics3D.Textures;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;
using SkiaSharp;
using ImageBrush = Avalonia.Media.ImageBrush;

namespace Beutl.HeadlessUITests;

// A material starts from a look, and has the picture of a value in the field of the value.
public sealed partial class ElementPanelTests
{
    [AvaloniaTest]
    public async Task A_look_sets_what_makes_it_and_leaves_the_color()
    {
        var material = new PBRMaterial { Albedo = { Value = Colors.Red } };
        using Panel_ panel = await OpenMaterialsAsync(material);
        ToggleButton[] tiles = [.. panel.View.GetVisualDescendants().OfType<MaterialLooksRow>().Single().GetVisualDescendants().OfType<ToggleButton>()];
        Assert.That(tiles.Select(tile => tile.IsChecked), Is.All.False, "It has numbers of its own.");

        HeadlessTestHelpers.Click(tiles[3], ticks: 3);
        Assert.Multiple(() =>
        {
            Assert.That((material.Metallic.Value, material.Roughness.Value, material.Albedo.Value), Is.EqualTo((1f, 0.04f, Colors.Red)));
            Assert.That(tiles.Select(tile => tile.IsChecked), Is.EqualTo(new bool?[] { false, false, false, true, false }));
        });

        HeadlessTestHelpers.Click(tiles[4], ticks: 3);
        Assert.That((material.Metallic.Value, material.Emissive.Value), Is.EqualTo((0f, Colors.White)));
        HeadlessTestHelpers.Click(tiles[4], ticks: 3);
        Assert.That(tiles[4].IsChecked, Is.True, "A click on the one that is taken leaves it.");

        panel.History.Undo();
        HeadlessTestHelpers.Render(3);
        Assert.That((material.Metallic.Value, material.Emissive.Value, tiles[3].IsChecked), Is.EqualTo((1f, Colors.Black, (bool?)true)), "A look is one step.");

        // A color whose components are apart is set as well.
        ComponentAnimations.Separate(material.Emissive);
        panel.History.Commit("test setup");
        HeadlessTestHelpers.Render(3);
        HeadlessTestHelpers.Click(tiles[4], ticks: 3);
        Assert.That((Shown(), tiles[4].IsChecked), Is.EqualTo((Colors.White, (bool?)true)));
        panel.History.Undo();
        HeadlessTestHelpers.Render(3);
        Assert.That(Shown(), Is.EqualTo(Colors.Black));
        Color Shown() => ((IComponentAnimation<Color>)material.Emissive.GetPropertyAnimation()!).GetEditingValue(MediaTime.Zero);

        material.Roughness.Expression = new StringExpression<float>("0.2");
        HeadlessTestHelpers.Render(3);
        HeadlessTestHelpers.Click(tiles[1], ticks: 3);
        Assert.That((material.Metallic.Value, material.Roughness.Value), Is.EqualTo((0f, 0.04f)), "What follows an expression stays, the rest changes.");

        panel.Element.IsLocked.Value = true;
        HeadlessTestHelpers.Render(3);
        HeadlessTestHelpers.Click(tiles[2], ticks: 3);
        Assert.That((material.Metallic.Value, tiles[2].IsEffectivelyEnabled), Is.EqualTo((0f, false)), "Not while the element is locked.");
    }

    [AvaloniaTest]
    public async Task Several_materials_take_a_look_together()
    {
        PBRMaterial[] materials = [new() { Roughness = { Value = 0.9f } }, new() { Metallic = { Value = 0.5f }, EmissiveIntensity = { Value = 2 }, AlbedoMap = { Value = new ImageTextureSource() } }];
        using Panel_ panel = await OpenMaterialsAsync(materials);
        Assert.That(FindPicture(panel, materials[0].AlbedoMap).ContentName.Value, Is.EqualTo(Strings.PropertyPanel_Mixed));
        Assert.That(Tiles().Select(tile => tile.IsChecked), Is.All.False, "Only the first is matte.");
        HeadlessTestHelpers.Click(Tiles()[2], ticks: 3);
        await panel.RestAsync();
        Assert.That(Tiles()[2].IsChecked, Is.True);
        Assert.That(materials.Select(material => (material.Metallic.Value, material.Roughness.Value)), Is.All.EqualTo((1f, 0.35f)));

        ToggleButton[] Tiles() => [.. panel.View.GetVisualDescendants().OfType<MaterialLooksRow>().Single().GetVisualDescendants().OfType<ToggleButton>()];
    }

    [AvaloniaTest]
    public async Task A_normal_map_brings_its_strength_and_a_picture_of_the_color_is_in_its_field()
    {
        var material = new PBRMaterial();
        using Panel_ panel = await OpenMaterialsAsync(material);
        string[] plain = ShownFields(panel);
        Assert.That(plain, Has.No.Member(GraphicsStrings.PBRMaterial_NormalMapStrength));
        // The color, the emission and the occlusion, and the two maps that stand alone.
        Assert.That(panel.View.GetVisualDescendants().OfType<TextureSlot>().Count(slot => slot.IsEffectivelyVisible), Is.EqualTo(5));

        string file = Path.Combine(TestShell.NewWorkspace("material"), "wood.png");
        AgentOptionCompareCardTests.WritePng(Path.GetDirectoryName(file)!, Path.GetFileName(file), SKColors.Peru);
        TextureSourceEditorViewModel normal = FindPicture(panel, material.NormalMap);
        normal.ChooseImage(file);
        HeadlessTestHelpers.Render(3);
        Assert.Multiple(() =>
        {
            Assert.That(((ImageTextureSource)material.NormalMap.Value!).Source.Value!.Uri.LocalPath, Is.EqualTo(file));
            Assert.That(normal.ContentName.Value, Is.EqualTo("wood.png"));
            Assert.That(ShownFields(panel), Has.Member(GraphicsStrings.PBRMaterial_NormalMapStrength));
        });

        // One menu, though the field around the frame opens it too.
        HeadlessTestHelpers.Click(FindField(panel, material.MetallicRoughnessMap).GetVisualDescendants().OfType<TextureSlot>().Single(), ticks: 3);
        FARadioMenuFlyoutItem[] choices = OpenChoices(panel);
        Assert.That(choices.Select(item => item.Text), Is.EqualTo(new[] { StatusStrings.None, GraphicsStrings.TextureSource_ImageFile, GraphicsStrings.DrawableTextureSource }));
        HeadlessTestHelpers.Click(choices[0]);
        HeadlessTestHelpers.Render(3);

        // The settings of the picture itself, such as an input that it follows.
        var slot = FindField(panel, material.NormalMap).GetVisualDescendants().OfType<TextureSlot>().Single();
        var menu = (FAMenuFlyout)slot.ContextFlyout!;
        menu.ShowAt(slot);
        HeadlessTestHelpers.Render(3);
        HeadlessTestHelpers.Click((FAMenuFlyoutItem)menu.Items[0]!);
        HeadlessTestHelpers.Render(4);
        Assert.That(Shown<ImageSourceEditor>(panel), Is.Not.Null);

        normal.Reset();
        HeadlessTestHelpers.Render(3);
        Assert.That(material.NormalMap.Value, Is.Null);
        Assert.That(ShownFields(panel), Is.EqualTo(plain));

        // The components of a color take the place of its field, so the picture gets one of its own.
        Assert.That(FindField(panel, material.AlbedoMap).IsEffectivelyVisible, Is.False);
        ((PropertyEditorViewModel)panel.View.GetVisualDescendants().OfType<ColorEditor>().First().DataContext!).SeparateComponents();
        HeadlessTestHelpers.Render(3);
        Assert.That(FindField(panel, material.AlbedoMap).IsEffectivelyVisible, Is.True);
    }

    [AvaloniaTest]
    public async Task A_click_on_the_frame_of_a_picture_offers_what_can_be_in_it()
    {
        string file = AgentOptionCompareCardTests.WritePng(TestShell.NewWorkspace("material"), "wood.png", SKColors.Peru);
        var source = new ImageSource();
        source.ReadFrom(new Uri(file));
        var material = new BasicMaterial { DiffuseMap = { Value = new ImageTextureSource { Source = { Value = source } } } };
        using Panel_ panel = await OpenMaterialsAsync(material);
        TextureSlot slot = panel.View.GetVisualDescendants().OfType<TextureSlot>().Single(one => one.IsEffectivelyVisible);
        await HeadlessTestHelpers.WaitUntilAsync(() => slot.GetVisualDescendants().OfType<Border>().Any(frame => frame.Background is ImageBrush));

        Choose(GraphicsStrings.DrawableTextureSource, taken: GraphicsStrings.TextureSource_ImageFile);
        Assert.That(material.DiffuseMap.Value, Is.InstanceOf<DrawableTextureSource>());
        Assert.That(slot.GetVisualDescendants().OfType<Border>().Any(frame => frame.Background is ImageBrush), Is.False);
        Choose(StatusStrings.None, taken: GraphicsStrings.DrawableTextureSource);
        Assert.That(material.DiffuseMap.Value, Is.Null);

        void Choose(string name, string taken)
        {
            slot.Open();
            HeadlessTestHelpers.Render(3);
            FARadioMenuFlyoutItem[] items = OpenChoices(panel);
            Assert.That(items.Where(item => item.IsChecked).Select(item => item.Text), Is.EqualTo(new[] { taken }));
            HeadlessTestHelpers.Click(items.Single(item => item.Text == name));
            HeadlessTestHelpers.Render(4);
        }
    }

    private static FARadioMenuFlyoutItem[] OpenChoices(Panel_ panel)
        => [.. panel.Window.OpenedPopups.Where(popup => popup.IsOpen).SelectMany(popup => popup.Child!.GetVisualDescendants().OfType<FARadioMenuFlyoutItem>())];

    private static TextureField FindField(Panel_ panel, IProperty picture)
        => panel.View.GetVisualDescendants().OfType<TextureField>().Single(field => PictureOf(field).PropertyAdapter.GetEngineProperty()!.Name == picture.Name);

    private static TextureSourceEditorViewModel FindPicture(Panel_ panel, IProperty picture) => PictureOf(FindField(panel, picture));

    private static TextureSourceEditorViewModel PictureOf(TextureField field) => (TextureSourceEditorViewModel)field.DataContext!;

    private static async Task<Panel_> OpenMaterialsAsync(params Material3D[] materials)
    {
        Panel_ panel = await Panel_.OpenAsync([.. materials.Select(material => (Func<EngineObject>)(() => new Cube3D { Material = { Value = material } }))]);
        panel.Window.Height = 1600;
        foreach (ToggleButton toggle in panel.View.GetVisualDescendants().OfType<ToggleButton>().Where(toggle => toggle.Name == "expandToggle").ToArray())
            toggle.IsChecked = true;
        HeadlessTestHelpers.Render(5);
        await panel.RestAsync();
        return panel;
    }
}
