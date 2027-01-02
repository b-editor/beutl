using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.PropertyEditors;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

public sealed partial class ElementPanelTests
{
    [AvaloniaTest]
    public async Task Two_properties_that_share_one_value_keep_sharing_it_through_a_drag()
    {
        using PointerLockScope pointer = PointerLockScope.Off(TestShell.Configuration.EditorConfig);
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape { Width = { Value = 100 }, Height = { Value = 100 } });
        Beutl.Controls.ControlConfiguration.SetConfiguration(panel.Window, TestShell.Configuration);
        var shape = (RectShape)panel.Object;
        ((PropertyEditorViewModel)panel.Field(shape.Width).DataContext!).SeparatedFrom!.UnseparateComponents();
        HeadlessTestHelpers.Render(4);
        var field = (VectorEditorBase)panel.Field(shape.Width);
        ((IConfigureUniformEditor)field.DataContext!).IsUniformEditorEnabled.Value = true;
        await panel.RestAsync();

        Drag(panel, BoundsOf(panel, FieldBorder(field)).Position + new Point(20, 16), new Vector(20, 0));
        Assert.That(shape.Width.Value, Is.GreaterThan(100));
        Assert.That(shape.Height.Value, Is.EqualTo(shape.Width.Value));
        Assert.That(field.IsUniformValue, Is.True);

        panel.History.Undo();
        HeadlessTestHelpers.Render(3);
        Assert.That(shape.Width.Value, Is.EqualTo(100));
        Assert.That(field.IsUniformValue, Is.True);

        shape.Height.Value = 50;
        HeadlessTestHelpers.Render(3);
        Assert.That(field.IsUniformValue, Is.False, "Values that stay apart show apart.");
    }

    [AvaloniaTest]
    public async Task The_button_of_several_numbers_stays_clear_of_the_light_of_a_short_one()
    {
        var shadow = new DropShadow { Position = { Value = new(0, 0) } };
        using Panel_ panel = await Panel_.OpenAsync(() => WithEffects(new RectShape(), shadow));
        panel.Window.Width = 480;
        OpenHeadings(panel.View);
        await panel.RestAsync();
        var field = (VectorEditorBase)panel.Field(shadow.Position);
        var button = (ComponentsButton)field.FieldAccessory!;
        Rect before = BoundsOf(panel, button);

        panel.Window.MouseMove(BoundsOf(panel, FieldBorder(field)).Position + new Point(20, 16));
        HeadlessTestHelpers.Render(2);
        HeadlessCapture.SaveIfRequested(panel.View, nameof(ElementPanelTests), "components-short");
        VectorFieldPanel inside = field.GetVisualDescendants().OfType<VectorFieldPanel>().Single();
        Border light = inside.GetVisualChildren().OfType<Border>().First(light => light.IsVisible);
        Assert.That(button.IsEffectivelyVisible, Is.True);
        Assert.That(BoundsOf(panel, button), Is.EqualTo(before));
        Assert.That(before.Right, Is.LessThanOrEqualTo(BoundsOf(panel, light).Left));
    }

    [AvaloniaTest]
    public async Task The_button_of_several_numbers_joins_unites_and_separates_them()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape { Width = { Value = 320 }, Height = { Value = 180 } });
        var shape = (RectShape)panel.Object;
        panel.Window.Width = 480;
        await panel.RestAsync();

        Rect width = BoundsOf(panel, panel.Field(shape.Width));
        Rect height = BoundsOf(panel, panel.Field(shape.Height));
        ComponentsButton apart = panel.View.GetVisualDescendants().OfType<ComponentsButton>()
            .Single(button => button.IsEffectivelyVisible && Math.Abs(BoundsOf(panel, button).Center.Y - width.Center.Y) < 2);
        Assert.That(apart.Opacity, Is.Zero, "It waits for the pointer.");
        Assert.That(height.Left - width.Right, Is.EqualTo(PropertyFieldsPanel.Gap), "It takes no room.");
        Assert.That(BoundsOf(panel, apart).Center.X, Is.EqualTo(width.Right + PropertyFieldsPanel.Gap / 2).Within(1));

        panel.Window.MouseMove(width.Center);
        HeadlessTestHelpers.Render(2);
        Assert.That(apart.Opacity, Is.EqualTo(1));
        HeadlessCapture.SaveIfRequested(panel.View, nameof(ElementPanelTests), "components-apart");
        Choose(apart, Strings.SeparateComponents, isChecked: true);

        var joined = (VectorEditorBase)panel.Field(shape.Width);
        Assert.That(panel.Field(shape.Height), Is.SameAs(joined));
        ComponentsButton button = (ComponentsButton)joined.FieldAccessory!;
        Assert.That(button.IsEffectivelyVisible, Is.True);
        Assert.That(BoundsOf(panel, button).Right, Is.LessThan(BoundsOf(panel, Boxes(joined)[0]).Right));
        panel.Window.MouseMove(BoundsOf(panel, button).Center);
        HeadlessTestHelpers.Render(2);
        HeadlessCapture.SaveIfRequested(panel.View, nameof(ElementPanelTests), "components-joined");
        HeadlessTestHelpers.Click(button);
        HeadlessTestHelpers.Render(2);
        HeadlessCapture.SaveIfRequested(panel.View, nameof(ElementPanelTests), "components-menu");
        button.Menu!.Hide();

        Choose(button, Strings.SameValueForAll, isChecked: false);
        Assert.That(shape.Height.Value, Is.EqualTo(320));
        Assert.That(joined.IsUniformValue, Is.True);
        Assert.That(button.IsEffectivelyVisible, Is.True);
        panel.Window.MouseMove(BoundsOf(panel, button).Center);
        HeadlessTestHelpers.Render(2);
        HeadlessCapture.SaveIfRequested(panel.View, nameof(ElementPanelTests), "components-same");

        Choose(button, Strings.SeparateComponents, isChecked: false);
        Assert.That(panel.Field(shape.Height), Is.Not.SameAs(panel.Field(shape.Width)));
        Choose(apart, Strings.SameValueForAll, isChecked: false);
        Assert.That(panel.Field(shape.Height), Is.SameAs(joined));
        Assert.That(joined.IsUniformValue, Is.True);

        static void Choose(ComponentsButton button, string text, bool isChecked)
        {
            TopLevel top = TopLevel.GetTopLevel(button)!;
            top.MouseMove(button.TranslatePoint(new Rect(button.Bounds.Size).Center, top)!.Value);
            HeadlessTestHelpers.Render(2);
            HeadlessTestHelpers.Click(button, move: true);
            HeadlessTestHelpers.Render(2);
            Assert.That(button.Menu, Is.Not.Null);
            FAMenuFlyout menu = button.Menu!;
            FAToggleMenuFlyoutItem item = menu.Items.OfType<FAToggleMenuFlyoutItem>().Single(item => item.Text == text);
            Assert.That(item.IsChecked, Is.EqualTo(isChecked));
            item.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            menu.Hide();
            HeadlessTestHelpers.Render(4);
        }
    }
}
