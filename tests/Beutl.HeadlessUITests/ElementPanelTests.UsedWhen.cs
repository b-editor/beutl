using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Engine;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Particles;
using Beutl.Graphics.Shapes;
using Beutl.Graphics3D.Lighting;
using Beutl.Language;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

// A setting that another one leaves without an effect has no field.
public sealed partial class ElementPanelTests
{
    // Read in the language of each test, as another test can change it.
    private static string[] PolygonFields => [GraphicsStrings.Bokeh_Sides, GraphicsStrings.Bokeh_Rotation];
    private static string[] DepthFields =>
        [GraphicsStrings.Bloom_DepthNear, GraphicsStrings.Bloom_DepthFar, GraphicsStrings.Bloom_DepthFalloff, GraphicsStrings.Bloom_InvertDepth];

    [AvaloniaTest]
    public async Task The_polygon_of_a_bokeh_brings_its_fields()
    {
        var bokeh = new Bokeh { Sides = { Value = 5 } };
        using Panel_ panel = await Panel_.OpenAsync(() => WithEffect(bokeh));
        Assert.That(EffectFields(panel), Is.Not.Empty.And.Not.SupersetOf(PolygonFields));
        Assert.That(EffectFields(panel), Has.None.AnyOf(PolygonFields));

        ((EnumEditorViewModel<BokehShape>)panel.Editor(bokeh.Shape)).ConfirmEdit(0, 1);
        HeadlessTestHelpers.Render(3);
        string[] shown = EffectFields(panel);
        Assert.Multiple(() =>
        {
            Assert.That(bokeh.Shape.Value, Is.EqualTo(BokehShape.Polygon));
            Assert.That(shown.Skip(Array.IndexOf(shown, GraphicsStrings.Bokeh_Shape) + 1).Take(2), Is.EqualTo(PolygonFields));
            Assert.That(panel.Field(bokeh.Sides).Bounds.Height, Is.GreaterThan(0));
        });

        panel.History.Undo();
        HeadlessTestHelpers.Render(3);
        Assert.Multiple(() =>
        {
            Assert.That(EffectFields(panel), Has.None.AnyOf(PolygonFields));
            Assert.That(bokeh.Sides.Value, Is.EqualTo(5), "A field that goes away keeps its value.");
        });
    }

    [AvaloniaTest]
    public async Task A_switch_that_changes_over_time_keeps_the_fields_it_brings()
    {
        var bloom = new Bloom();
        using Panel_ panel = await Panel_.OpenAsync(() => WithEffect(bloom));
        Assert.That(EffectFields(panel), Is.Not.Empty.And.None.AnyOf(DepthFields));

        bloom.UseDepth.SetKeyFrameAnimation(new KeyFrameAnimation<bool> { KeyFrames = { new KeyFrame<bool>() } });
        HeadlessTestHelpers.Render(3);
        Assert.That(EffectFields(panel), Is.SupersetOf(DepthFields));
    }

    [AvaloniaTest]
    public async Task Several_elements_show_a_field_that_one_of_them_uses()
    {
        using Panel_ panel = await Panel_.OpenAsync(
            () => WithEffect(new Bokeh()), () => WithEffect(new Bokeh { Shape = { Value = BokehShape.Polygon } }));
        Assert.That(EffectFields(panel), Is.SupersetOf(PolygonFields));

        using Panel_ without = await Panel_.OpenAsync(() => WithEffect(new Bokeh()), () => WithEffect(new Bokeh()));
        Assert.That(EffectFields(without), Is.Not.Empty.And.None.AnyOf(PolygonFields));
    }

    [AvaloniaTest]
    public async Task A_light_without_shadows_has_no_fields_for_them()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new PointLight3D());
        var light = (PointLight3D)panel.Object;
        Assert.That(ShownFields(panel), Has.Member(GraphicsStrings.Light3D_CastsShadow).And.No.Member(GraphicsStrings.Light3D_ShadowStrength));

        light.CastsShadow.Value = true;
        HeadlessTestHelpers.Render(3);
        Assert.That(ShownFields(panel), Has.Member(GraphicsStrings.Light3D_ShadowStrength));
    }

    [AvaloniaTest]
    public async Task Only_a_box_of_an_emitter_has_a_height()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new ParticleEmitter { EmitterShape = { Value = EmitterShape.Line } });
        var emitter = (ParticleEmitter)panel.Object;
        Assert.That(Sizes(), Is.EqualTo(new[] { GraphicsStrings.ParticleEmitter_EmitterWidth }));

        emitter.EmitterShape.Value = EmitterShape.Box;
        HeadlessTestHelpers.Render(3);
        Assert.That(Sizes(), Is.EqualTo(new[] { GraphicsStrings.ParticleEmitter_EmitterSize }));

        string[] Sizes()
            => [.. panel.View.GetVisualDescendants().OfType<PropertyEditor>()
                .Where(editor => editor.IsEffectivelyVisible)
                .Select(editor => editor.FieldName)
                .OfType<string>()
                .Where(name => name == GraphicsStrings.ParticleEmitter_EmitterSize
                    || name == GraphicsStrings.ParticleEmitter_EmitterWidth
                    || name == GraphicsStrings.ParticleEmitter_EmitterHeight)];
    }

    private static RectShape WithEffect(FilterEffect effect)
        => new() { FilterEffect = { Value = new FilterEffectGroup { Children = { effect } } } };

    // The names of the fields of the only effect, in their order, as far as they show.
    private static string[] EffectFields(Panel_ panel)
    {
        ObjectRow row = panel.EffectRows.Single();
        ((FilterEffectEditorViewModel)row.DataContext!).IsExpanded.Value = true;
        HeadlessTestHelpers.Render(3);
        return
        [
            .. row.GetVisualDescendants().OfType<PropertyEditor>()
                .Where(field => field.IsEffectivelyVisible && field.FieldName is not null).Select(field => field.FieldName!),
        ];
    }
}
