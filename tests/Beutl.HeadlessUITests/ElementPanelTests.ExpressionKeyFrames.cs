using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.PropertyEditors;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

// The menu items that put keyframes in place of an expression or a loop.
public sealed partial class ElementPanelTests
{
    [AvaloniaTest]
    public async Task An_expression_becomes_keyframes_in_one_step()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape(), start: 1);
        IExpressionProperty<float> width = ((RectShape)panel.Object).Width;
        width.Expression = new StringExpression<float>("(float)Time * 100 + 50");
        panel.History.Commit("test setup");
        HeadlessTestHelpers.Render(3);
        FAMenuFlyoutItem item = OpenConversion(panel, width, "convertExpressionItem");
        Assert.Multiple(() =>
        {
            Assert.That(item.Text, Is.EqualTo(Strings.ConvertExpressionToKeyFrames));
            Assert.That(item.IsEnabled, Is.True);
            Assert.That(MenuOf(panel, width).FindMenuItem("convertLoopItem")!.IsVisible, Is.False);
        });

        Click(item);

        Assert.Multiple(() =>
        {
            Assert.That(width.HasExpression, Is.False);
            Assert.That(width.GetKeyFrameAnimation()!.KeyFrames.Cast<KeyFrame<float>>().Select(key => (key.KeyTime.Value.ToSeconds(), key.Value.Value)),
                Is.EqualTo(new[] { (0d, 50f), (2d, 250f) }), "From the start of the element to its end.");
            Assert.That(panel.History.HasPendingOperations, Is.False);
        });
        HeadlessTestHelpers.Render(2);
        Assert.That(OpenConversion(panel, width, "convertExpressionItem", isVisible: false).IsVisible, Is.False);

        panel.History.Undo();
        Assert.Multiple(() =>
        {
            Assert.That(width.Expression?.ExpressionString, Is.EqualTo("(float)Time * 100 + 50"));
            Assert.That(width.GetKeyFrameAnimation(), Is.Null);
        });
    }

    [AvaloniaTest]
    public async Task A_loop_becomes_keyframes_where_its_own_item_is()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        IExpressionProperty<float> width = ((RectShape)panel.Object).Width;
        Animate(width, (0, 10), (0.4, 60), (0.8, 10));
        width.Expression = new StringExpression<float>("LoopOut(LoopMode.Cycle)");
        panel.History.Commit("test setup");
        HeadlessTestHelpers.Render(3);
        FAMenuFlyoutItem item = OpenConversion(panel, width, "convertLoopItem");
        Assert.Multiple(() =>
        {
            Assert.That(item.Text, Is.EqualTo(Strings.ConvertLoopToKeyFrames));
            Assert.That(MenuOf(panel, width).FindMenuItem("convertExpressionItem")!.IsVisible, Is.False);
        });

        Click(item);

        Assert.That(width.HasExpression, Is.False);
        Assert.That(width.GetKeyFrameAnimation()!.KeyFrames.Cast<KeyFrame<float>>().Select(key => key.Value.Value),
            Is.EqualTo(new[] { 10f, 60, 10, 60, 10, 60 }));
        panel.History.Undo();
        Assert.Multiple(() =>
        {
            Assert.That(width.HasExpression, Is.True);
            Assert.That(width.GetKeyFrameAnimation()!.KeyFrames, Has.Count.EqualTo(3));
        });
    }

    [AvaloniaTest]
    public async Task An_expression_without_a_value_stays_and_says_why()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        IExpressionProperty<float> width = ((RectShape)panel.Object).Width;
        width.Expression = new StringExpression<float>("1 / (1 - (int)Time)");
        panel.History.Commit("test setup");
        HeadlessTestHelpers.Render(3);

        Click(OpenConversion(panel, width, "convertExpressionItem"));

        Assert.Multiple(() =>
        {
            Assert.That(width.Expression?.ExpressionString, Is.EqualTo("1 / (1 - (int)Time)"));
            Assert.That(width.GetKeyFrameAnimation(), Is.Null);
            Assert.That(ShownExpressionEditor(panel)?.ExpressionText, Is.EqualTo("1 / (1 - (int)Time)"), "It is open to be corrected.");
            Assert.That(ShownExpressionEditor(panel)?.ErrorMessage, Is.Not.Empty.And.Not.Null);
        });
    }

    [AvaloniaTest]
    public async Task Each_of_several_elements_gets_the_keyframes_of_its_own_expression()
    {
        using Panel_ panel = await Panel_.OpenAsync(
            () => new RectShape { Width = { Expression = new StringExpression<float>("(float)Time * 100") } },
            () => new RectShape { Width = { Expression = new StringExpression<float>("(float)Time * 50") } });

        Click(OpenConversion(panel, ((RectShape)panel.Object).Width, "convertExpressionItem"));

        float[][] values = [.. panel.Elements.Select(element => ((RectShape)element.Objects[0]).Width.GetKeyFrameAnimation()!
            .KeyFrames.Cast<KeyFrame<float>>().Select(key => key.Value.Value).ToArray())];
        Assert.That(values, Is.EqualTo(new float[][] { [0, 200], [0, 100] }));
        panel.History.Undo();
        Assert.That(panel.Elements.Select(element => ((RectShape)element.Objects[0]).Width.HasExpression), Is.All.True);
    }

    // The keyframes of a long element are made apart from the window, where the user can go on.
    [AvaloniaTest]
    public async Task An_expression_set_while_keyframes_are_made_for_the_last_one_stays()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        IExpressionProperty<float> width = ((RectShape)panel.Object).Width;
        panel.Element.Length.Value = MediaTime.FromSeconds(200);
        width.Expression = new StringExpression<float>("(float)Time");
        PropertyEditorViewModel editor = panel.Editor(width);

        Task conversion = editor.ConvertExpressionToKeyFramesAsync();
        width.Expression = new StringExpression<float>("(float)Time * 2");
        await conversion;

        Assert.That(width.Expression?.ExpressionString, Is.EqualTo("(float)Time * 2"));
        await editor.ConvertExpressionToKeyFramesAsync();
        Assert.That(((KeyFrame<float>)width.GetKeyFrameAnimation()!.KeyFrames[^1]).Value.Value, Is.EqualTo(400));
    }

    [AvaloniaTest]
    public async Task Keyframes_that_were_edited_or_locked_while_their_loop_is_converted_are_not_overwritten()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        IExpressionProperty<float> width = ((RectShape)panel.Object).Width;
        panel.Element.Length.Value = MediaTime.FromSeconds(200);
        Animate(width, (0, 10), (50, 60), (100, 10));
        width.Expression = new StringExpression<float>("LoopOut(LoopMode.Cycle)");
        panel.History.Commit("test setup");
        PropertyEditorViewModel editor = panel.Editor(width);

        Task conversion = editor.ConvertExpressionToKeyFramesAsync();
        panel.Element.IsLocked.Value = true;
        await conversion;
        Assert.That(width.HasExpression, Is.True, "It is locked.");

        panel.Element.IsLocked.Value = false;
        conversion = editor.ConvertExpressionToKeyFramesAsync();
        ((KeyFrame<float>)width.GetKeyFrameAnimation()!.KeyFrames[1]).Value.Value = 80;
        await conversion;
        Assert.That(width.GetKeyFrameAnimation()!.KeyFrames.Cast<KeyFrame<float>>().Select(key => key.Value.Value),
            Is.EqualTo(new[] { 10f, 80, 10, 80, 10 }));
    }

    // The long ones are made apart from the window too. One that fails says which it is, and the others go on.
    [AvaloniaTest]
    public async Task Of_several_elements_those_without_a_value_stay_and_are_named()
    {
        using Panel_ panel = await Panel_.OpenAsync(
            () => new RectShape { Width = { Expression = new StringExpression<float>("(float)Time") } },
            () => new RectShape { Width = { Expression = new StringExpression<float>("1 / (100 - (int)Time)") } });
        foreach (Element element in panel.Elements) element.Length.Value = MediaTime.FromSeconds(200);
        panel.Elements[1].Name.Value = "Second";
        panel.History.Commit("test setup");

        Task<IReadOnlyList<(string? Element, string Error)>> conversion =
            panel.Editor(((RectShape)panel.Object).Width).ConvertExpressionToKeyFramesAsync();
        Assert.That(conversion.IsCompleted, Is.False);

        Assert.That((await conversion).Select(item => item.Element), Is.EqualTo(new[] { "Second" }));
        Assert.That(panel.Elements.Select(element => ((RectShape)element.Objects[0]).Width.HasExpression), Is.EqualTo(new[] { false, true }));
    }

    [AvaloniaTest]
    public async Task A_link_to_another_property_is_not_offered_as_keyframes()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        var shape = (RectShape)panel.Object;
        shape.Width.Expression = new StringExpression<float>($"GetProperty<float>(\"{shape.Id.Value}.Height\")");
        HeadlessTestHelpers.Render(3);

        Assert.That(panel.Editor(shape.Width).CanConvertExpression, Is.False);
    }

    private static PropertyEditorMenu MenuOf(Panel_ panel, IProperty property)
        => panel.Field(property).GetVisualDescendants().OfType<PropertyEditorMenu>().First();

    private static FAMenuFlyoutItem OpenConversion(Panel_ panel, IProperty property, string name, bool isVisible = true)
    {
        OpenMenuItem(panel, property);
        FAMenuFlyoutItem item = MenuOf(panel, property).FindMenuItem(name)!;
        Assert.That(item.IsVisible, Is.EqualTo(isVisible));
        return item;
    }

    private static void Click(FAMenuFlyoutItem item)
    {
        item.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        HeadlessTestHelpers.Render(4);
    }

    private static ExpressionEditorFlyoutPresenter? ShownExpressionEditor(Panel_ panel)
        => panel.Window.OpenedPopups.Select(popup => popup.Child).OfType<Avalonia.Visual>()
            .SelectMany(child => child.GetSelfAndVisualDescendants().OfType<ExpressionEditorFlyoutPresenter>()).SingleOrDefault();
}
