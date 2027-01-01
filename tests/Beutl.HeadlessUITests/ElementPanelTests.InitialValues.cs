using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.PropertyEditors;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;

namespace Beutl.HeadlessUITests;

// What an effect starts with when it is added, and what its rows go back to.
public sealed partial class ElementPanelTests
{
    [AvaloniaTest]
    public async Task The_rows_of_an_added_effect_go_back_to_what_it_was_added_with()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        var shape = (RectShape)panel.Object;
        var list = (FilterEffectEditorViewModel)panel.Editor(shape.FilterEffect);
        list.AddItem(typeof(DropShadow));
        list.AddItem(typeof(Dilate));
        await panel.RestAsync();
        foreach (ObjectRow row in panel.EffectRows)
            ((FilterEffectEditorViewModel)row.DataContext!).IsExpanded.Value = true;
        await panel.RestAsync();

        var effects = ((FilterEffectGroup)shape.FilterEffect.Value!).Children;
        var shadow = (DropShadow)effects[0];
        var dilate = (Dilate)effects[1];
        (Graphics.Point, float) added = (shadow.Position.Value, dilate.RadiusY.Value);
        shadow.Position.Value = default;
        dilate.RadiusY.Value = 0;

        PropertyEditorViewModel position = panel.Editor(shadow.Position);
        position.SeparateComponents();
        await panel.RestAsync();
        ComponentEditors parts = panel.View.GetVisualDescendants().OfType<ComponentEditors>().Single(editors => editors.Combined?.DataContext == position);
        parts.GetVisualDescendants().OfType<Controls.PropertyEditors.PropertyEditor>()
            .Select(editor => editor.DataContext).OfType<PropertyEditorViewModel>().First(part => part != position).Reset();
        panel.Editor(dilate.RadiusY).Reset();

        Assert.Multiple(() =>
        {
            Assert.That(added, Is.EqualTo((new Graphics.Point(10, 10), 5f)));
            Assert.That(ComponentAnimations.Separate(shadow.Position).Components.Select(component => component.Value), Is.EqualTo(new object[] { 10f, 0f }));
            Assert.That(dilate.RadiusY.Value, Is.EqualTo(5f));
        });
    }
}
