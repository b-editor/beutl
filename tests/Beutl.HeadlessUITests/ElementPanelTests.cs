using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Collections;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Particles;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Point = Avalonia.Point;
using RelativePoint = Beutl.Graphics.RelativePoint;
using RelativeUnit = Beutl.Graphics.RelativeUnit;
using TextBlock = Beutl.Graphics.Shapes.TextBlock;

namespace Beutl.HeadlessUITests;

// The page of the element property tab that has an element's common settings as fields.
[TestFixture]
public sealed partial class ElementPanelTests
{
    [AvaloniaTest]
    public async Task The_sections_follow_what_the_object_is_with_its_place_its_look_and_its_effects()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new TextBlock { Text = { Value = "Title" } });

        Assert.Multiple(() =>
        {
            Assert.That(panel.Sections.Select(section => section.Title),
                Is.EqualTo(new[] { null, GraphicsStrings.Placement, GraphicsStrings.Appearance, GraphicsStrings.Effects }));
            Assert.That(panel.FieldNames(0).Take(3), Is.EqualTo(new[]
            {
                GraphicsStrings.TextBlock_Text, GraphicsStrings.TextBlock_FontFamily, GraphicsStrings.TextBlock_FontWeight,
            }));
            Assert.That(panel.Placement.Fields.Cast<PropertyEditorViewModel>().Select(field => field.HeaderWithoutUnit), Is.EqualTo(new[]
            {
                GraphicsStrings.Position,
                GraphicsStrings.Scale, GraphicsStrings.Rotation,
            }));
            Assert.That(panel.FieldNames(2), Is.EqualTo(new[]
            {
                GraphicsStrings.Fill, GraphicsStrings.Stroke, GraphicsStrings.Opacity, GraphicsStrings.Drawable_BlendMode,
            }));
        });
    }

    [AvaloniaTest]
    public async Task A_position_typed_into_its_field_goes_into_the_transform_of_the_element()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        var translate = (TranslateTransform)panel.Transforms[0];

        panel.Type(translate.X, "120");
        Assert.That(translate.X.Value, Is.EqualTo(120));

        panel.History.Undo();
        Assert.That(translate.X.Value, Is.Zero);
    }

    [AvaloniaTest]
    public async Task Tab_goes_from_one_value_to_the_next_and_commits_what_was_typed()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        var translate = (TranslateTransform)panel.Transforms[0];
        HeadlessTestHelpers.Click(panel.Field(translate.X));
        TextBox x = Box(translate.X);
        x.SelectAll();
        panel.Window.KeyTextInput("40");
        panel.Window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
        HeadlessTestHelpers.Render(2);
        Assert.Multiple(() =>
        {
            Assert.That(translate.X.Value, Is.EqualTo(40));
            Assert.That(panel.History.HasPendingOperations, Is.False);
            Assert.That(Box(translate.Y).IsKeyboardFocusWithin, Is.True);
        });

        TextBox Box(IProperty property) => panel.Field(property).GetVisualDescendants().OfType<TextBox>().First();
    }

    [AvaloniaTest]
    public async Task A_moving_value_shows_two_decimals_until_its_box_is_edited()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        IExpressionProperty<float> x = ((TranslateTransform)panel.Transforms[0]).X;
        KeyFrameAnimation<float> animation = Animate(x, (0, -700), (1.2, 0));
        panel.History.Commit("test setup");
        panel.Clock.Seek(MediaTime.FromSeconds(0.4));
        HeadlessTestHelpers.Render(3);
        TextBox box = panel.Field(x).GetVisualDescendants().OfType<TextBox>().First();
        Assert.That(box.Text, Is.EqualTo("-466.67"));

        HeadlessTestHelpers.Click(panel.Field(x));
        Assert.Multiple(() =>
        {
            Assert.That(box.Text, Does.StartWith("-466.666"), "What is edited is the whole value.");
            Assert.That(box.SelectedText, Is.EqualTo(box.Text), "What is typed first replaces it.");
        });

        panel.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        HeadlessTestHelpers.Render(2);
        Assert.Multiple(() =>
        {
            Assert.That(box.Text, Is.EqualTo("-466.67"));
            Assert.That(animation.KeyFrames, Has.Count.EqualTo(2), "Looking at the value adds no keyframe.");
            Assert.That(panel.History.HasPendingOperations, Is.False);
        });
    }

    // Objects of older projects can lack a transform the panel has a field for.
    [AvaloniaTest]
    public async Task A_missing_transform_joins_the_others_with_the_first_edit_and_not_before()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        ICoreList<Transform> transforms = panel.Transforms;
        var rotation = new RotationTransform(30);
        transforms.Replace([rotation]);
        panel.History.Commit("test setup");
        HeadlessTestHelpers.Render(3);
        Assert.Multiple(() =>
        {
            Assert.That(transforms, Is.EqualTo(new Transform[] { rotation }), "Showing an object does not change it.");
            Assert.That(panel.History.HasPendingOperations, Is.False);
            Assert.That(panel.Placement.Fields, Has.Count.EqualTo(3));
            Assert.That(panel.Placement.Units.All(unit => unit.HasFields), Is.True);
        });

        var x = (PropertyEditorViewModel)panel.Placement.Fields[0];
        panel.Type(x, "40");
        Assert.Multiple(() =>
        {
            Assert.That(transforms, Has.Count.EqualTo(2));
            Assert.That((transforms[0] as TranslateTransform)?.X.Value, Is.EqualTo(40), "The position applies last.");
            Assert.That(transforms[1], Is.SameAs(rotation));
            Assert.That(panel.Placement.Fields[0], Is.SameAs(x), "The field that was edited stays.");
        });

        panel.History.Undo();
        HeadlessTestHelpers.Render(2);
        Assert.Multiple(() =>
        {
            Assert.That(transforms, Is.EqualTo(new Transform[] { rotation }));
            Assert.That(panel.Placement.Fields, Has.Count.EqualTo(3));
        });

        panel.Type(Nested(panel, panel.Placement.Fields[0], 1), "7");
        Assert.That((transforms[0] as TranslateTransform)?.Y.Value, Is.EqualTo(7), "The field works again after the undo.");

        panel.History.Undo();
        panel.History.Redo();
        HeadlessTestHelpers.Render(2);
        Assert.That((transforms[0] as TranslateTransform)?.Y.Value, Is.EqualTo(7));
    }

    [AvaloniaTest]
    public async Task A_movement_started_on_a_missing_transform_has_its_key_at_the_playhead()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape(), start: 1);
        panel.Transforms.Clear();
        panel.History.Commit("test setup");
        panel.Clock.Seek(MediaTime.FromSeconds(1.5));
        HeadlessTestHelpers.Render(3);

        ((PropertyEditorViewModel)panel.Placement.Fields[0]).StartAnimation(panel.Clock.CurrentTime.Value);

        var translate = (TranslateTransform)panel.Transforms.Single();
        var animation = (KeyFrameAnimation<float>)translate.X.GetPropertyAnimation()!;
        Assert.That(animation.KeyFrames.Single().KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(0.5)),
            "The key's time counts from the start of the element.");
        panel.History.Undo();
        Assert.That(panel.Transforms, Is.Empty);
    }

    [AvaloniaTest]
    public async Task The_sides_of_the_scale_get_fields_of_their_own_when_asked_for_or_when_they_differ()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        var scale = panel.Transforms.OfType<ScaleTransform>().Single();
        IPropertyEditorContext shared = panel.Placement.Fields[1];
        PropertyEditorHostCommand command = ((PropertyEditorViewModel)shared).HostCommand!;
        Assert.That(command.IsAvailable(), Is.True);

        command.Run();
        await panel.RestAsync();
        Assert.Multiple(() =>
        {
            Assert.That(panel.Placement.Fields, Has.Count.EqualTo(4));
            Assert.That(panel.Placement.Fields[1], Is.SameAs(shared));
            Assert.That(command.IsAvailable(), Is.False);
        });

        panel.Type(scale.ScaleX, "80");
        panel.Type(scale.ScaleX, "100");
        Assert.That(panel.Placement.Fields, Has.Count.EqualTo(4), "A field does not vanish while its value passes the default.");
    }

    [AvaloniaTest]
    public async Task A_flip_changes_the_sign_of_every_keyframe_and_is_one_step()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        var scale = panel.Transforms.OfType<ScaleTransform>().Single();
        KeyFrameAnimation<float> animation = Animate(scale.ScaleY, (0, 100), (0.5, 60));
        panel.History.Commit("test setup");
        HeadlessTestHelpers.Render(2);

        panel.Placement.FlipVertically();
        panel.Placement.FlipHorizontally();
        Assert.Multiple(() =>
        {
            Assert.That(Values(animation), Is.EqualTo(new[] { -100f, -60f }));
            Assert.That(scale.ScaleX.Value, Is.EqualTo(-100));
            Assert.That(panel.Placement.IsFlippedVertically.Value, Is.True);
            Assert.That(panel.Placement.IsFlippedHorizontally.Value, Is.True);
        });

        panel.History.Undo();
        panel.History.Undo();
        Assert.Multiple(() =>
        {
            Assert.That(Values(animation), Is.EqualTo(new[] { 100f, 60f }));
            Assert.That(scale.ScaleX.Value, Is.EqualTo(100));
        });
    }

    [AvaloniaTest]
    public async Task A_place_of_the_origin_is_picked_from_its_window()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        OriginButton origin = panel.View.GetVisualDescendants().OfType<OriginButton>().Single();
        HeadlessTestHelpers.Click(origin.FindControl<Button>("button")!);
        var places = (UniformGrid)origin.FindControl<UniformGrid>("places")!;
        await HeadlessTestHelpers.WaitUntilAsync(() => places.Children.Count == 9);
        HeadlessTestHelpers.Render(3);
        Assert.That(places.Children.Cast<RadioButton>().Single(place => place.IsChecked == true), Is.SameAs(places.Children[4]));

        HeadlessTestHelpers.Click(places.Children[2]);
        Assert.Multiple(() =>
        {
            Assert.That(((Drawable)panel.Object).TransformOrigin.Value, Is.EqualTo(new RelativePoint(1, 0, RelativeUnit.Relative)));
            Assert.That(((RadioButton)places.Children[2]).IsChecked, Is.True);
        });
    }

    [AvaloniaTest]
    public async Task An_effect_opens_in_place_says_what_it_is_set_to_and_goes_back_to_what_it_is_added_with()
    {
        var shadow = new DropShadow { Position = { Value = new Graphics.Point(0, 6) } };
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape
        {
            FilterEffect = { Value = new FilterEffectGroup { Children = { shadow, new Blur() } } },
        });
        ObjectRow row = panel.EffectRows[0];
        var viewModel = (FilterEffectEditorViewModel)row.DataContext!;
        Assert.Multiple(() =>
        {
            Assert.That(panel.EffectRows, Has.Length.EqualTo(2));
            Assert.That(viewModel.IsExpanded.Value, Is.False);
            Assert.That(viewModel.Summary.Value, Does.EndWith("0, 6"));
            Assert.That(row.FindControl<Button>("resetButton")!.IsVisible, Is.False);
        });

        HeadlessTestHelpers.Click(row.FindControl<ToggleButton>("reorderHandle")!);
        HeadlessTestHelpers.Render(4);
        PropertyEditor[] fields = [.. row.GetVisualDescendants().OfType<PropertyEditor>().Where(field => field.IsEffectivelyVisible)];
        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsExpanded.Value, Is.True);
            Assert.That(fields, Is.Not.Empty);
            Assert.That(fields.Select(field => field.EditorStyle), Is.All.EqualTo(PropertyEditorStyle.Field));
            Assert.That(viewModel.Summary.Value, Is.Null, "An open row says nothing, as its fields do.");
        });

        shadow.ShadowOnly.Value = true;
        panel.History.Commit("test setup");
        HeadlessTestHelpers.Click(row.FindControl<Button>("resetButton")!);
        Assert.Multiple(() =>
        {
            Assert.That(shadow.Position.Value, Is.EqualTo(new Graphics.Point(10, 10)));
            Assert.That(shadow.ShadowOnly.Value, Is.False);
        });
        panel.History.Undo();
        Assert.Multiple(() =>
        {
            Assert.That(shadow.Position.Value, Is.EqualTo(new Graphics.Point(0, 6)), "The reset is one step.");
            Assert.That(shadow.ShadowOnly.Value, Is.True);
        });

        HeadlessTestHelpers.Click(row.FindControl<ToggleButton>("visibilityButton")!);
        Assert.That(shadow.IsEnabled.Value, Is.False);
        HeadlessTestHelpers.Click(row.FindControl<Button>("deleteButton")!);
        Assert.That(((FilterEffectGroup)((Drawable)panel.Object).FilterEffect.Value!).Children, Has.Count.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task A_row_dragged_over_the_next_one_moves_its_effect_in_one_step()
    {
        var shadow = new DropShadow();
        var blur = new Blur();
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape
        {
            FilterEffect = { Value = new FilterEffectGroup { Children = { shadow, blur } } },
        });
        ICoreList<FilterEffect> effects = ((FilterEffectGroup)((Drawable)panel.Object).FilterEffect.Value!).Children;
        await panel.RestAsync();

        Point start = Grip(panel.EffectRows[0]);
        Point end = Grip(panel.EffectRows[1]);
        panel.Window.MouseDown(start, MouseButton.Left);
        panel.Window.MouseMove(start.WithY(start.Y + 8), RawInputModifiers.LeftMouseButton);
        panel.Window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        panel.Window.MouseUp(end, MouseButton.Left);
        await panel.RestAsync();
        Assert.Multiple(() =>
        {
            Assert.That(effects, Is.EqualTo(new FilterEffect[] { blur, shadow }));
            Assert.That(panel.EffectRows.Select(row => ((FilterEffectEditorViewModel)row.DataContext!).Value.Value),
                Is.EqualTo(new FilterEffect[] { blur, shadow }));
            Assert.That(panel.EffectRows.Select(row => ((FilterEffectEditorViewModel)row.DataContext!).IsExpanded.Value),
                Is.All.False, "The press that starts a drag opens nothing.");
        });

        panel.History.Undo();
        Assert.That(effects, Is.EqualTo(new FilterEffect[] { shadow, blur }));

        Point Grip(ObjectRow row)
            => row.FindControl<ToggleButton>("reorderHandle")!.TranslatePoint(new Point(11, 15), panel.Window)!.Value;
    }

    [AvaloniaTest]
    public async Task Separated_parts_of_a_value_are_fields_that_share_rows()
    {
        var shadow = new DropShadow { Position = { Value = new Graphics.Point(3, 6) } };
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape
        {
            FilterEffect = { Value = new FilterEffectGroup { Children = { shadow } } },
        });
        ObjectRow row = panel.EffectRows[0];
        HeadlessTestHelpers.Click(row.FindControl<ToggleButton>("reorderHandle")!);
        HeadlessTestHelpers.Render(4);
        PropertyEditorViewModel position = row.GetVisualDescendants().OfType<Vector2Editor<float>>()
            .Select(editor => editor.DataContext).OfType<PropertyEditorViewModel>()
            .First(editor => editor.EngineProperties.Contains(shadow.Position));

        position.SeparateComponents();
        HeadlessTestHelpers.Render(4);
        NumberEditor<float>[] parts = [.. row.GetVisualDescendants().OfType<NumberEditor<float>>()
            .Where(editor => editor.IsEffectivelyVisible && editor.FindAncestorOfType<ComponentEditors>()?.Combined?.DataContext == position)];
        Assert.Multiple(() =>
        {
            Assert.That(parts.Select(part => part.Value), Is.EqualTo(new[] { 3f, 6f }));
            Assert.That(parts.Select(part => part.EditorStyle), Is.All.EqualTo(PropertyEditorStyle.Field));
            Assert.That(Top(parts[0]), Is.EqualTo(Top(parts[1])));
        });

        double Top(Control control) => control.TranslatePoint(default, panel.View)!.Value.Y;
    }

    [AvaloniaTest]
    public async Task The_unit_of_separated_numbers_is_a_field_above_the_row_that_they_share()
    {
        var mosaic = new MosaicEffect();
        using Panel_ panel = await Panel_.OpenAsync(() => WithEffects(new RectShape(), mosaic));
        OpenHeadings(panel.View);
        await panel.RestAsync();
        PropertyEditorViewModel origin = panel.Editor(mosaic.Origin);
        origin.SeparateComponents();
        await panel.RestAsync();

        ComponentEditors apart = panel.View.GetVisualDescendants().OfType<ComponentEditors>().Single(editors => editors.Combined?.DataContext == origin);
        PropertyEditor[] fields = [.. apart.GetVisualDescendants().OfType<PropertyEditor>().Where(field => field.IsEffectivelyVisible)];
        Avalonia.Rect[] places = [.. fields.Select(field => new Avalonia.Rect(field.TranslatePoint(default, apart)!.Value, field.Bounds.Size))];
        Assert.Multiple(() =>
        {
            Assert.That(fields.Select(field => field.EditorStyle), Is.EqualTo(Enumerable.Repeat(PropertyEditorStyle.Field, 3)));
            Assert.That(places[0].Width, Is.EqualTo(apart.Bounds.Width));
            Assert.That(places[1].Top, Is.EqualTo(places[2].Top).And.EqualTo(places[0].Bottom + 8));
        });
    }

    [AvaloniaTest]
    public async Task The_menu_of_separated_components_uses_the_field_layout_and_keeps_its_button()
    {
        var mosaic = new MosaicEffect();
        using Panel_ panel = await Panel_.OpenAsync(() => WithEffects(new RectShape(), mosaic));
        OpenHeadings(panel.View);
        await panel.RestAsync();
        PropertyEditorViewModel origin = panel.Editor(mosaic.Origin);
        origin.SeparateComponents();
        await panel.RestAsync();

        ComponentEditors apart = panel.View.GetVisualDescendants().OfType<ComponentEditors>()
            .Single(editors => editors.Combined?.DataContext == origin);
        PropertyEditorMenu headerMenu = apart.GetVisualDescendants().OfType<PropertyEditorMenu>()
            .Single(menu => menu.IsEffectivelyVisible && ReferenceEquals(menu.DataContext, origin));
        Button button = headerMenu.GetVisualDescendants().OfType<Button>().First();
        button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        HeadlessTestHelpers.Render(3);
        var flyout = (FAMenuFlyout)button.ContextFlyout!;
        try
        {
            FAMenuFlyoutItem unseparate = headerMenu.FindMenuItem("unseparateComponentsItem")!;
            FAMenuFlyoutItem reset = headerMenu.FindMenuItem("resetItem")!;
            FAMenuFlyoutItem all = headerMenu.FindMenuItem("allPropertiesItem")!;
            Assert.Multiple(() =>
            {
                Assert.That(headerMenu.IsVisible, Is.True);
                Assert.That(headerMenu.IsField, Is.False);
                Assert.That(headerMenu.UsesFieldMenuLayout, Is.True);
                Assert.That(unseparate.IsVisible, Is.True);
                Assert.That(headerMenu.FindMenuItem("separateComponentsItem")!.IsVisible, Is.False);
                Assert.That(headerMenu.FindMenuItem("startMovementItem")!.IsVisible, Is.False);
                Assert.That(headerMenu.FindMenuItem("editAnimationItem")!.IsVisible, Is.False);
                Assert.That(flyout.Items.OfType<FAToggleMenuFlyoutItem>().Single(i => i.Name == "uniformEditorToggle").IsVisible, Is.False);
                Assert.That(all.IsVisible, Is.True);
                Assert.That(flyout.Items.IndexOf(reset), Is.GreaterThan(flyout.Items.IndexOf(unseparate)));
            });
            all.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            HeadlessTestHelpers.Render(2);
            Assert.That(panel.Tab.ShowsAllProperties.Value, Is.True);
        }
        finally
        {
            flyout.Hide();
        }
    }

    // Older projects can hold one effect without a group around it.
    [AvaloniaTest]
    public async Task An_effect_that_is_in_no_group_has_a_row_which_deletes_it()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape { FilterEffect = { Value = new Blur() } });
        ObjectRow row = panel.EffectRows.Single();
        var viewModel = (FilterEffectEditorViewModel)row.DataContext!;
        Assert.That(viewModel.IsExpanded.Value, Is.False);

        viewModel.IsExpanded.Value = true;
        HeadlessTestHelpers.Render(3);
        HeadlessTestHelpers.Click(row.FindControl<Button>("deleteButton")!);
        HeadlessTestHelpers.Render(2);
        Assert.Multiple(() =>
        {
            Assert.That(((Drawable)panel.Object).FilterEffect.Value, Is.Null);
            Assert.That(panel.EffectRows, Is.Empty);
        });
    }

    [AvaloniaTest]
    public async Task A_click_on_a_missing_stroke_makes_one_and_opens_its_settings()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        var shape = (RectShape)panel.Object;
        PenField field = panel.View.GetVisualDescendants().OfType<PenField>().Single();
        Assert.That(((PenEditorViewModel)field.DataContext!).ThicknessText.Value, Is.Null);

        HeadlessTestHelpers.Click(field.FindControl<Button>("fieldButton")!);
        HeadlessTestHelpers.Render(4);
        var viewModel = (PenEditorViewModel)field.DataContext!;
        Assert.Multiple(() =>
        {
            Assert.That(shape.Pen.Value?.Thickness.Value, Is.EqualTo(4));
            Assert.That(shape.Pen.Value?.Brush.Value, Is.InstanceOf<SolidColorBrush>());
            Assert.That(viewModel.ThicknessText.Value, Is.EqualTo("4"));
            Assert.That(viewModel.MajorProperties, Is.Not.Empty);
            Assert.That(viewModel.MinorProperties, Is.Not.Empty);
        });

        panel.History.Undo();
        Assert.That(shape.Pen.Value, Is.Null);
    }

    [AvaloniaTest]
    public async Task The_colors_of_a_fill_open_beside_the_panel_and_cover_no_field()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        panel.Window.Width = 1200;
        panel.View.Width = 400;
        panel.View.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right;
        HeadlessTestHelpers.Render(3);
        Button field = panel.View.GetVisualDescendants().OfType<BrushEditor>().First(editor => editor.IsEffectivelyVisible)
            .FindControl<Button>("fieldButton")!;

        HeadlessTestHelpers.Click(field);
        HeadlessTestHelpers.Render(4);
        Control window = panel.Window.GetVisualDescendants().OfType<BrushEditorFlyoutPresenter>().Single();
        Assert.That(window.TranslatePoint(new Point(window.Bounds.Width, 0), panel.Window)!.Value.X, Is.LessThanOrEqualTo(800));

        HeadlessTestHelpers.Click(field);
        HeadlessTestHelpers.Render(4);
        Assert.That(panel.Window.GetVisualDescendants().OfType<BrushEditorFlyoutPresenter>(), Is.Empty, "A second click closes them.");
    }

    [AvaloniaTest]
    public async Task Different_values_of_several_elements_are_mixed_until_one_is_typed()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape(), () => new RectShape { Opacity = { Value = 40 } });
        IProperty<float> opacity = ((Drawable)panel.Object).Opacity;
        PropertyEditor field = panel.Field(opacity);
        PropertyFieldPanel inside = field.GetVisualDescendants().OfType<PropertyFieldPanel>().First();
        Assert.Multiple(() =>
        {
            Assert.That(PropertyFieldPanel.GetMixedText(inside), Is.EqualTo(Strings.PropertyPanel_Mixed));
            Assert.That(inside.Children[^1].Opacity, Is.Zero);
            Assert.That(field.UnitSymbol, Is.Null);
        });

        panel.Type(opacity, "70");
        HeadlessTestHelpers.Render(3);
        Assert.Multiple(() =>
        {
            Assert.That(panel.Elements.Select(element => ((Drawable)element.Objects[0]).Opacity.Value), Is.All.EqualTo(70));
            Assert.That(PropertyFieldPanel.GetMixedText(inside), Is.Null);
            Assert.That(field.UnitSymbol, Is.EqualTo("%"));
        });
    }

    [AvaloniaTest]
    public async Task The_head_names_the_element_and_turns_it_off_locks_it_and_renames_it()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        ElementHeadViewModel head = panel.Tab.Head.Value!;
        string kind = TypeDisplayHelpers.GetLocalizedName(typeof(RectShape));
        string length = string.Format(Strings.PropertyPanel_Seconds, "2.00");
        panel.Element.Name.Value = "";
        Assert.Multiple(() =>
        {
            Assert.That(head.Name.Value, Is.EqualTo(kind), "An element without a name goes by what it is.");
            Assert.That(head.Description.Value, Is.EqualTo(length));
        });

        head.Rename(" Underline ");
        Assert.Multiple(() =>
        {
            Assert.That(panel.Element.Name.Value, Is.EqualTo("Underline"));
            Assert.That(head.Description.Value, Is.EqualTo($"{kind} ・ {length}"));
        });

        ElementHeadView view = panel.View.GetVisualDescendants().OfType<ElementHeadView>().Single();
        HeadlessTestHelpers.Click(view.FindControl<ToggleButton>("visibilityButton")!);
        Assert.That(panel.Element.IsEnabled.Value, Is.False);

        HeadlessTestHelpers.Click(view.FindControl<Button>("lockButton")!);
        HeadlessTestHelpers.Render(3);
        Button unlock = panel.View.FindControl<Button>("unlockButton")!;
        Assert.Multiple(() =>
        {
            Assert.That(panel.Element.IsLocked.Value, Is.True);
            Assert.That(head.Description.Value, Does.EndWith(Strings.PropertyPanel_Locked));
            Assert.That(panel.Field(((RectShape)panel.Object).Width).IsReadOnly, Is.True);
            Assert.That(unlock.IsVisible, Is.True);
        });

        HeadlessTestHelpers.Click(unlock);
        Assert.That(panel.Element.IsLocked.Value, Is.False);
    }

    [AvaloniaTest]
    public async Task The_time_line_goes_to_the_keyframe_that_is_clicked_and_follows_a_drag()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape(), start: 1);
        var shape = (RectShape)panel.Object;
        Animate(shape.Width, (0, 10), (0.7, 60));
        Animate(shape.Height, (1.5, 10));
        await HeadlessTestHelpers.WaitUntilAsync(() => panel.Tab.Head.Value!.TimeLine.Times.Value.Count == 3);
        HeadlessTestHelpers.Render(2);
        ElementTimeLine line = panel.View.GetVisualDescendants().OfType<ElementTimeLine>().Single();
        Assert.That(line.Times, Is.EqualTo(new[] { 0, 0.7, 1.5 }.Select(MediaTime.FromSeconds)));

        // Three pixels beside the diamond still go to it, not to the time below the pointer.
        Point key = line.TranslatePoint(new Point((line.Bounds.Width * 0.7 / 2) + 3, line.Bounds.Height / 2), panel.Window)!.Value;
        panel.Window.MouseDown(key, MouseButton.Left);
        Assert.That(panel.Clock.CurrentTime.Value, Is.EqualTo(MediaTime.FromSeconds(1.7)));

        Rational rate = panel.Element.FindHierarchicalParent<Scene>().GetFrameRate();
        Drag(0.37);
        Assert.That(panel.Clock.CurrentTime.Value, Is.EqualTo(MediaTime.FromSeconds(1.74).RoundToFrame(rate, MidpointRounding.AwayFromZero)));
        Drag(1);
        Assert.That(panel.Clock.CurrentTime.Value, Is.EqualTo(MediaTime.FromSeconds(3) - MediaTime.FromFrames(1, rate)),
            "The element is no longer there at its end.");
        panel.Window.MouseUp(key, MouseButton.Left);

        panel.Window.MouseMove(HeadlessTestHelpers.Center(panel.Field(shape.Height), panel.Window));
        HeadlessTestHelpers.Render(2);
        Assert.That(line.PointedTimes, Is.EqualTo(new[] { MediaTime.FromSeconds(1.5) }), "Only the keys of the field under the pointer stay in color.");

        // Where the width has one already.
        ((KeyFrameAnimation<float>)shape.Height.GetPropertyAnimation()!).KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(0.7) } }, out _);
        HeadlessTestHelpers.Render(2);
        Assert.That(line.PointedTimes, Is.EqualTo(new[] { MediaTime.FromSeconds(0.7), MediaTime.FromSeconds(1.5) }));

        void Drag(double part)
            => panel.Window.MouseMove(line.TranslatePoint(new Point(line.Bounds.Width * part, 5), panel.Window)!.Value);
    }

    [AvaloniaTest]
    public async Task The_menu_of_a_text_opens_the_expression_editor_below_the_field()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new TextBlock { Text = { Value = "words" } });
        AssertOpensBelow(panel, panel.Field(((TextBlock)panel.Object).Text), "editExpressionItem");
    }

    [AvaloniaTest]
    public async Task A_text_variable_of_a_page_is_renamed_below_its_field()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new HtmlClip { Variables = { new HtmlTextVariable { Name = { Value = "words" } } } });
        await panel.RestAsync();
        AssertOpensBelow(panel, panel.View.GetVisualDescendants().OfType<PropertyEditor>().Single(field => field.Header == "words"), "renameNamedValueItem");
    }

    // The button of a field is hidden while it has nothing to say, and no window opens at it then.
    private static void AssertOpensBelow(Panel_ panel, PropertyEditor field, string command)
    {
        PropertyEditorMenu menu = field.GetVisualDescendants().OfType<PropertyEditorMenu>().Single();
        Assert.That(menu.IsVisible, Is.False);

        menu.FindMenuItem(command)!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        HeadlessTestHelpers.Render(2);
        Control window = panel.Window.OpenedPopups.Single().Child!;
        Assert.That(window.PointToScreen(default).Y, Is.GreaterThanOrEqualTo(field.PointToScreen(new Point(0, field.Bounds.Height)).Y));
    }

    [AvaloniaTest]
    public async Task Every_property_is_one_page_further_and_can_be_searched()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        PropertyEditorMenu menu = panel.Field(((RectShape)panel.Object).Width).GetVisualDescendants().OfType<PropertyEditorMenu>().Single();
        FAMenuFlyoutItem all = menu.FindMenuItem("allPropertiesItem")!;
        all.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return panel.View.GetVisualDescendants().OfType<EngineObjectPropertyView>().Any(view => view.IsEffectivelyVisible);
        });
        Assert.That(panel.Tab.ShowsAllProperties.Value, Is.True);
        await panel.RestAsync();

        EngineObjectPropertyView list = panel.View.GetVisualDescendants().OfType<EngineObjectPropertyView>().Single();
        int rows = VisibleRows(list);
        panel.View.FindControl<TextBox>("searchBox")!.Text = GraphicsStrings.Opacity;
        HeadlessTestHelpers.Render(2);
        Assert.That(VisibleRows(list), Is.EqualTo(1).And.LessThan(rows));

        panel.Tab.Element.Value = null;
        HeadlessTestHelpers.Render(2);
        panel.Tab.Element.Value = panel.Element;
        await panel.RestAsync();
        list = panel.View.GetVisualDescendants().OfType<EngineObjectPropertyView>().Single();
        Assert.That(VisibleRows(list), Is.EqualTo(1), "The rows of a newly shown element are searched as well.");

        panel.View.FindControl<TextBox>("searchBox")!.Text = GraphicsStrings.Scale;
        HeadlessTestHelpers.Render(2);
        Assert.That(VisibleRows(list), Is.EqualTo(1), "The scale is inside the row of the transform.");

        panel.View.FindControl<TextBox>("searchBox")!.Text = "no such property";
        HeadlessTestHelpers.Render(2);
        Assert.That(panel.View.FindControl<Avalonia.Controls.TextBlock>("nothingFound")!.IsVisible, Is.True);

        HeadlessTestHelpers.Click(panel.View.FindControl<Button>("backButton")!);
        Assert.Multiple(() =>
        {
            Assert.That(panel.Tab.ShowsAllProperties.Value, Is.False);
            Assert.That(panel.View.FindControl<TextBox>("searchBox")!.Text, Is.Null.Or.Empty);
        });

        static int VisibleRows(EngineObjectPropertyView view)
            => Enumerable.Range(0, view.propertiesList.ItemCount).Count(i => view.propertiesList.ContainerFromIndex(i)?.IsVisible == true);
    }

    [AvaloniaTest]
    public async Task An_edited_property_is_found_in_its_row_and_one_the_panel_leaves_out_in_the_list()
    {
        var blur = new Blur();
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape
        {
            FilterEffect = { Value = new FilterEffectGroup { Children = { new FilterEffectGroup { Children = { blur } } } } },
        });
        IPropertyEditorContext? revealed = null;
        using IDisposable subscription = panel.Tab.RevealRequested.Subscribe(request => revealed = request.Property);

        Assert.That(panel.Tab.Reveal(blur, nameof(Blur.Sigma)), Is.True);
        var row = (FilterEffectEditorViewModel)panel.EffectRows[0].DataContext!;
        Assert.Multiple(() =>
        {
            Assert.That(row.IsExpanded.Value, Is.True, "The rows on the way to the property open.");
            Assert.That((revealed as PropertyEditorViewModel)?.PropertyAdapter.GetEngineProperty(), Is.SameAs(blur.Sigma));
            Assert.That(panel.Tab.ShowsAllProperties.Value, Is.False);
        });

        Assert.That(panel.Tab.Reveal(panel.Transforms[0], nameof(TranslateTransform.Y)), Is.True);
        Assert.That(revealed, Is.SameAs(panel.Placement.Fields[0]));
    }

    [AvaloniaTest]
    public async Task The_movement_window_changes_how_a_value_gets_from_key_to_key()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape(), start: 1);
        var shape = (RectShape)panel.Object;
        KeyFrameAnimation<float> animation = Animate(shape.Width, (0, 10), (0.5, 60), (1.5, 90));
        panel.History.Commit("test setup");
        panel.Clock.Seek(MediaTime.FromSeconds(1.2));
        HeadlessTestHelpers.Render(3);
        using var movement = new MovementViewModel(panel.Editor(shape.Width));
        Assert.Multiple(() =>
        {
            Assert.That(movement.Position.Value, Is.EqualTo("1 / 2"));
            Assert.That(movement.HasPrevious.Value, Is.False);
            Assert.That(movement.Length.Value, Is.EqualTo(string.Format(Strings.PropertyPanel_Seconds, "0.50")));
            Assert.That(((PropertyEditorViewModel<float>)movement.Start.Value!).GetEditingValue(), Is.EqualTo(10));
            Assert.That(((PropertyEditorViewModel<float>)movement.End.Value!).GetEditingValue(), Is.EqualTo(60));
        });

        // The end of a part is the start of the next one, which the window does not go on to when it has been played.
        await movement.PlayAsync();
        Assert.That((movement.Position.Value, panel.Clock.CurrentTime.Value), Is.EqualTo(("1 / 2", MediaTime.FromSeconds(1.2))));

        movement.GoToNext();
        Assert.That(movement.Position.Value, Is.EqualTo("2 / 2"));
        var view = new MovementView { DataContext = movement };
        var window = new Window { Content = view, Width = 400, Height = 600 };
        window.Show();
        HeadlessTestHelpers.Render(3);
        EasingPicker easings = view.GetVisualDescendants().OfType<EasingPicker>().Single();
        EasingListHelper.ChooseWay(easings, EasingWay.InOut);
        Assert.Multiple(() =>
        {
            Assert.That(animation.KeyFrames[2].Easing.Value, Is.InstanceOf<CubicEaseInOut>());
            Assert.That(animation.KeyFrames[1].Easing.Value, Is.Not.InstanceOf<CubicEaseInOut>());
        });

        // The list goes with the part that is shown.
        movement.GoToPrevious();
        HeadlessTestHelpers.Render(2);
        Assert.That(EasingListHelper.Ways(easings).SelectedIndex, Is.Zero);
        EasingListHelper.ChooseKind(easings, typeof(HoldEasing));
        Assert.That(animation.KeyFrames[1].Easing.Value, Is.InstanceOf<HoldEasing>());
        Assert.That(animation.KeyFrames[2].Easing.Value, Is.InstanceOf<CubicEaseInOut>());
        panel.History.Undo();
        movement.GoToNext();
        window.Close();

        ((PropertyEditorViewModel<float>)movement.End.Value!).SetValue(90, 120);
        Assert.That(((KeyFrame<float>)animation.KeyFrames[2]).Value.Value, Is.EqualTo(120));
        panel.History.Undo();
        panel.History.Undo();
        Assert.That(animation.KeyFrames[2].Easing.Value, Is.Not.InstanceOf<CubicEaseInOut>());

        bool ended = false;
        movement.Ended += (_, _) => ended = true;
        movement.Remove();
        Assert.Multiple(() =>
        {
            Assert.That(shape.Width.GetPropertyAnimation(), Is.Null);
            Assert.That(shape.Width.Value, Is.EqualTo(90), "The value stays where the movement ended.");
            Assert.That(ended, Is.True);
        });
        panel.History.Undo();
        Assert.That(shape.Width.GetPropertyAnimation(), Is.SameAs(animation));
    }

    // The playhead can go on to the next part meanwhile, and an undo takes the drag back.
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task A_drag_of_a_handle_ends_with_the_keyframe_it_began_with(bool isUndone)
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape(), start: 1);
        var shape = (RectShape)panel.Object;
        KeyFrameAnimation<float> animation = Animate(shape.Width, (0, 10), (0.5, 60), (1.5, 90));
        var first = new SplineEasing(0.2f, 0.3f, 0.7f, 0.9f);
        var second = new SplineEasing(0.4f, 0.1f, 0.6f, 0.8f);
        (animation.KeyFrames[1].Easing.Value, animation.KeyFrames[2].Easing.Value) = (first, second);
        panel.History.Commit("test setup");
        panel.Clock.Seek(MediaTime.FromSeconds(1.2));
        int undo = panel.History.UndoCount;
        using var movement = new MovementViewModel(panel.Editor(shape.Width));
        var window = new Window { Content = new MovementView { DataContext = movement }, Width = 400, Height = 600 };
        window.Show();
        try
        {
            HeadlessTestHelpers.Render(3);
            EasingCurveEditor curve = window.GetVisualDescendants().OfType<EasingCurveEditor>().Single();
            Avalonia.Rect plot = new Avalonia.Rect(curve.Bounds.Size).Deflate(12);
            Point press = At(0.2, 0.3);
            TimelineTestHost.WaitForHitTest(window, curve, press);
            window.MouseMove(press);
            window.MouseDown(press, MouseButton.Left);
            window.MouseMove(At(0.3, 0.5));
            Assert.That(animation.KeyFrames[1].Easing.Value, Is.Not.SameAs(first));

            if (isUndone) await ((IUndoRedoEditorContext)panel.EditorContext).UndoAsync();
            else panel.Clock.Seek(MediaTime.FromSeconds(1.8));
            HeadlessTestHelpers.Settle();
            window.MouseMove(At(0.5, 0.5));
            window.MouseUp(At(0.5, 0.5), MouseButton.Left);
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(animation.KeyFrames[2].Easing.Value, Is.SameAs(second));
                if (isUndone) Assert.That(animation.KeyFrames[1].Easing.Value, Is.SameAs(first));
                else Assert.That((double)((SplineEasing)animation.KeyFrames[1].Easing.Value).X1, Is.EqualTo(0.3).Within(0.01));
                Assert.That(panel.History.UndoCount, Is.EqualTo(isUndone ? undo : undo + 1));
                Assert.That(panel.History.IsEditing, Is.False);
            });

            Point At(double x, double y)
                => curve.TranslatePoint(new Point(plot.X + (x * plot.Width), plot.Bottom - (y * plot.Height)), window)!.Value;
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task A_closed_movement_window_follows_its_keyframe_no_more()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape(), start: 1);
        var shape = (RectShape)panel.Object;
        KeyFrameAnimation<float> animation = Animate(shape.Width, (0, 10), (0.5, 60));
        var movement = new MovementViewModel(panel.Editor(shape.Width));
        var view = new MovementView { DataContext = movement };
        var window = new Window { Content = view, Width = 400, Height = 600 };
        window.Show();
        HeadlessTestHelpers.Render(3);
        EasingPicker easings = view.GetVisualDescendants().OfType<EasingPicker>().Single();
        animation.KeyFrames[1].Easing.Value = new HoldEasing();
        Assert.That(easings.Value, Is.InstanceOf<HoldEasing>());

        window.Close();
        movement.Dispose();
        animation.KeyFrames[1].Easing.Value = new BounceEaseOut();
        Assert.That(easings.Value, Is.InstanceOf<HoldEasing>());
    }

    // A keyframe does not know what its value is for.
    [AvaloniaTest]
    public async Task The_values_of_a_movement_have_the_steps_and_the_unit_of_the_property()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape { FilterEffect = { Value = new Bloom() } });
        IExpressionProperty<float> intensity = ((Bloom)((RectShape)panel.Object).FilterEffect.Value!).Intensity;
        Animate(intensity, (0, 0), (1, 1));
        ((FilterEffectEditorViewModel)panel.EffectRows[0].DataContext!).IsExpanded.Value = true;
        HeadlessTestHelpers.Render(4);
        PropertyEditorViewModel field = panel.Editor(intensity);
        using var movement = new MovementViewModel(field);
        var end = (PropertyEditorViewModel)movement.End.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(end.PropertyAdapter.GetAttributes().OfType<NumberStepAttribute>().Single().SmallChange, Is.EqualTo(0.01));
            Assert.That(end.UnitSymbol, Is.EqualTo(field.UnitSymbol));
            Assert.That(end.HeaderWithoutUnit, Is.EqualTo(Strings.Movement_End));
        });
    }

    [AvaloniaTest]
    public async Task The_movement_button_of_a_color_opens_its_own_window_alone_which_is_dim_while_the_element_is_locked()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape { FilterEffect = { Value = new DropShadow() } });
        IExpressionProperty<Color> color = ((DropShadow)((RectShape)panel.Object).FilterEffect.Value!).Color;
        Animate(color, (0, Colors.Red), (1, Colors.Blue));
        ((FilterEffectEditorViewModel)panel.EffectRows[0].DataContext!).IsExpanded.Value = true;
        HeadlessTestHelpers.Render(4);
        HeadlessTestHelpers.Click(panel.Field(color).GetVisualDescendants().OfType<MovementButton>().Single());
        HeadlessTestHelpers.Render(4);
        MovementView window = panel.Window.GetVisualDescendants().OfType<MovementView>().Single();
        Assert.That(panel.Window.GetVisualDescendants().OfType<DraggablePickerFlyoutPresenter>().Single().Content, Is.SameAs(window));

        PropertyFieldsPanel values = window.GetVisualDescendants().OfType<PropertyFieldsPanel>().First();
        Assert.That(values.IsEffectivelyEnabled, Is.True);
        panel.Element.IsLocked.Value = true;
        HeadlessTestHelpers.Render(2);
        Assert.That(values.IsEffectivelyEnabled, Is.False);
    }

    [AvaloniaTest]
    public async Task A_movement_is_played_alone_while_the_timeline_loops_another_range()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        var shape = (RectShape)panel.Object;
        Animate(shape.Width, (1, 10), (1.4, 60));
        panel.EditorContext.FindToolTab<TimelineTabViewModel>()!.FrameSelection.Value = new(MediaTime.Zero, MediaTime.FromSeconds(0.4));
        panel.EditorContext.Player.IsLoopEnabled.Value = true;
        using var movement = new MovementViewModel(panel.Editor(shape.Width));
        var shown = new List<MediaTime>();
        using IDisposable subscription = panel.Clock.CurrentTime.Subscribe(shown.Add);
        await movement.PlayAsync().WaitAsync(TestLimits.Hang);
        Assert.Multiple(() =>
        {
            // Between where the playhead was and where it goes back to.
            Assert.That(shown.Skip(1).SkipLast(1), Has.All.InRange(MediaTime.FromSeconds(1), MediaTime.FromSeconds(1.5)));
            Assert.That(panel.Clock.CurrentTime.Value, Is.EqualTo(MediaTime.Zero));
        });
    }

    // A player that still renders its last frame keeps the window's playing waiting.
    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task A_movement_is_not_played_on_once_its_window_is_closed(bool closesBeforeItStarts)
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        var shape = (RectShape)panel.Object;
        Animate(shape.Width, (1, 10), (3, 60));
        IPreviewPlayer player = panel.EditorContext.Player;
        var movement = new MovementViewModel(panel.Editor(shape.Width));
        var shown = new List<MediaTime>();
        using IDisposable subscription = panel.Clock.CurrentTime.Subscribe(shown.Add);
        if (closesBeforeItStarts) player.Play();
        Task playing = movement.PlayAsync();
        if (!closesBeforeItStarts)
            await HeadlessTestHelpers.WaitUntilAsync(() => panel.Clock.CurrentTime.Value > MediaTime.FromSeconds(1));

        movement.Dispose();
        await playing.WaitAsync(TestLimits.Hang);
        await HeadlessTestHelpers.WaitUntilAsync(() => !player.IsPlaying.Value);
        HeadlessTestHelpers.Settle(4);
        Assert.Multiple(() =>
        {
            Assert.That(shown, Has.All.LessThan(MediaTime.FromSeconds(closesBeforeItStarts ? 1 : 3)));
            Assert.That(panel.Clock.CurrentTime.Value, Is.LessThan(MediaTime.FromSeconds(1)), "The playhead goes back to where it was.");
        });
    }

    // The frame at the end of the scene is not shown, and one before it can be left out by a slow render.
    [AvaloniaTest]
    [TestCase(2)]
    [TestCase(1)]
    public async Task A_movement_at_the_end_of_the_scene_or_behind_it_goes_back_to_where_the_playhead_was(double end)
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        var shape = (RectShape)panel.Object;
        panel.EditorContext.Scene.Duration.Value = MediaTime.FromSeconds(end);
        Animate(shape.Width, (1.6, 10), (2, 60));
        using var movement = new MovementViewModel(panel.Editor(shape.Width));
        await movement.PlayAsync().WaitAsync(TestLimits.Hang);
        Assert.That((panel.EditorContext.Player.IsPlaying.Value, panel.Clock.CurrentTime.Value), Is.EqualTo((false, MediaTime.Zero)));
    }

    [AvaloniaTest]
    public async Task A_movement_that_is_played_again_on_the_way_goes_back_to_where_the_playhead_was_at_first()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        var shape = (RectShape)panel.Object;
        Animate(shape.Width, (1, 10), (1.8, 60));
        using var movement = new MovementViewModel(panel.Editor(shape.Width));
        Task first = movement.PlayAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => panel.Clock.CurrentTime.Value > MediaTime.FromSeconds(1));
        await movement.PlayAsync().WaitAsync(TestLimits.Hang);
        Assert.That((first.IsCompletedSuccessfully, panel.Clock.CurrentTime.Value), Is.EqualTo((true, MediaTime.Zero)));
    }

    [AvaloniaTest]
    public async Task A_player_that_does_not_play_leaves_the_playhead_where_it_was()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        var shape = (RectShape)panel.Object;
        Animate(shape.Width, (1, 10), (1.8, 60));
        using var movement = new MovementViewModel(panel.Editor(shape.Width));
        panel.EditorContext.IsEnabled.Value = false;
        await movement.PlayAsync().WaitAsync(TestLimits.Hang);
        Assert.That(panel.Clock.CurrentTime.Value, Is.EqualTo(MediaTime.Zero));
    }

    [AvaloniaTest]
    public async Task A_movement_is_seen_however_long_its_first_frame_takes()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        var shape = (RectShape)panel.Object;
        Animate(shape.Width, (1, 10), (2.5, 60));
        // It starts with the movement: the preview draws the frame at 0 s, and a drawable that has not changed is not drawn again.
        var gate = new GatedDrawable();
        await TestShell.AddElementAsync(panel.EditorContext, () => gate, MediaTime.FromSeconds(1), MediaTime.FromSeconds(1), 1);
        using var movement = new MovementViewModel(panel.Editor(shape.Width));
        var shown = new List<MediaTime>();
        using IDisposable subscription = panel.Clock.CurrentTime.Subscribe(shown.Add);
        Task arrival = gate.Close();
        Task playing;
        try
        {
            playing = movement.PlayAsync();
            await arrival.WaitAsync(TestLimits.Hang);
            // Longer than the movement, which would be over by then if it went on meanwhile.
            await Task.Delay(1800);
        }
        finally
        {
            gate.Open();
        }

        await playing.WaitAsync(TestLimits.Hang);
        Assert.That(shown, Has.Some.InRange(MediaTime.FromSeconds(1.1), MediaTime.FromSeconds(2.5)));
    }

    [AvaloniaTest]
    public async Task The_part_of_a_movement_follows_a_move_of_the_element()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape(), start: 1);
        var shape = (RectShape)panel.Object;
        Animate(shape.Width, (0, 10), (1, 60));
        panel.Clock.Seek(MediaTime.FromSeconds(1.5));
        var parts = new List<bool?>();
        using IDisposable subscription = MovementPart.Observe(panel.Editor(shape.Width)).Subscribe(part => parts.Add(part?.HoldsPlayhead));
        panel.Element.Start.Value = MediaTime.FromSeconds(5);
        HeadlessTestHelpers.Settle();
        Assert.That((parts[0], parts[^1]), Is.EqualTo(((bool?)true, (bool?)false)));
    }

    [AvaloniaTest]
    public async Task Fields_share_a_row_only_while_the_panel_is_wide_enough()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        var shape = (RectShape)panel.Object;
        Assert.That(Top(shape.Width), Is.EqualTo(Top(shape.Height)));

        panel.Window.Width = 280;
        HeadlessTestHelpers.Render(4);
        Assert.That(Top(shape.Width), Is.LessThan(Top(shape.Height)));

        double Top(IProperty property) => panel.Field(property).TranslatePoint(default, panel.View)!.Value.Y;
    }

    [AvaloniaTest]
    public async Task No_tooltip_of_the_panel_names_the_type_of_a_value()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new TextBlock
        {
            FilterEffect = { Value = new FilterEffectGroup { Children = { new DropShadow() } } },
        });
        ((FilterEffectEditorViewModel)panel.EffectRows[0].DataContext!).IsExpanded.Value = true;
        HeadlessTestHelpers.Render(4);

        string type = string.Format(Strings.PropertyHover_Type, "");
        string[] tips = [.. panel.View.GetVisualDescendants().OfType<Control>().Select(ToolTip.GetTip).OfType<string>()];
        Assert.Multiple(() =>
        {
            Assert.That(tips, Is.Not.Empty);
            Assert.That(tips.Where(tip => tip.Contains(type)), Is.Empty);
        });
    }

    // By the name and the kind of the value alone, so that a field stays where it is while its value changes.
    [AvaloniaTest]
    public async Task A_name_too_long_for_half_a_row_gets_a_whole_one_and_a_pair_stays_together()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new ParticleEmitter { EmitterShape = { Value = EmitterShape.Box } });
        var emitter = (ParticleEmitter)panel.Object;
        IProperty[] order = [.. emitter.GetDisplayProperties()];
        Assert.Multiple(() =>
        {
            Assert.That(order.Where(property => HasField(property) && panel.Field(property).IsNameCut).Select(property => property.Name),
                Is.Empty);
            Assert.That(panel.Field(emitter.EmitterWidth), Is.SameAs(panel.Field(emitter.EmitterHeight)));
            Assert.That(Bounds(emitter.TurbulenceStrength).Width, Is.EqualTo(Bounds(emitter.EmitterWidth).Width).Within(1));
        });

        Avalonia.Rect before = Bounds(emitter.EmitterWidth);
        emitter.EmitterWidth.Value = 123456.75f;
        HeadlessTestHelpers.Render(3);
        Assert.That(Bounds(emitter.EmitterWidth), Is.EqualTo(before));

        bool HasField(IProperty property)
            => panel.Tab.Items[0].Fields.Find(emitter, property.Name) is PropertyEditorViewModel
               && panel.Editor(property) is var viewModel
               && panel.View.GetVisualDescendants().OfType<PropertyEditor>().Any(editor => editor.DataContext == viewModel && editor.IsEffectivelyVisible);

        Avalonia.Rect Bounds(IProperty property)
        {
            PropertyEditor field = panel.Field(property);
            return new Avalonia.Rect(field.TranslatePoint(default, panel.View)!.Value, field.Bounds.Size);
        }
    }

    private static float[] Values(KeyFrameAnimation<float> animation)
        => [.. animation.KeyFrames.Cast<KeyFrame<float>>().Select(key => key.Value.Value)];

    private static KeyFrameAnimation<T> Animate<T>(IExpressionProperty<T> property, params (double Time, T Value)[] keys)
    {
        var animation = new KeyFrameAnimation<T>();
        foreach ((double time, T value) in keys)
        {
            animation.KeyFrames.Add(new KeyFrame<T>
            {
                KeyTime = { Value = MediaTime.FromSeconds(time) },
                Value = { Value = value },
            });
        }

        ((IAnimatablePropertyAdapter)PropertyAdapters.PropertyAdapterFactory.CreateAdapter(property, property.GetOwnerObject()!))
            .Animation = animation;
        return animation;
    }

    // The property tab showing the panel of an element, or of several, two seconds long each.
    private sealed class Panel_ : IDisposable
    {
        private Panel_(EditViewModel editor, Element[] elements, ElementPropertyTabViewModel tab)
        {
            EditorContext = editor;
            Elements = elements;
            Tab = tab;
            View = new ElementPropertyTabView { DataContext = tab };
            Window = new Window { Content = View, Width = 400, Height = 1000 };
            Window.Show();
            HeadlessTestHelpers.Render(4);
        }

        public EditViewModel EditorContext { get; }

        public Element[] Elements { get; }

        public Element Element => Elements[0];

        // The object the panel shows: the element's, or the copy that stands for those of several.
        public EngineObject Object => Tab.DisplayedElement.Value!.Objects[0];

        public ElementPropertyTabViewModel Tab { get; }

        public ElementPropertyTabView View { get; }

        public Window Window { get; }

        public HistoryManager History => EditorContext.HistoryManager;

        public IEditorClock Clock => (IEditorClock)EditorContext.GetService(typeof(IEditorClock))!;

        public ICoreList<Transform> Transforms => ((TransformGroup)((Drawable)Object).Transform.Value!).Children;

        public IReadOnlyList<PropertySectionViewModel> Sections => Tab.Items[0].Fields.Sections;

        public PlacementSectionViewModel Placement => Sections.OfType<PlacementSectionViewModel>().Single();

        public ObjectRow[] EffectRows
            => [.. View.GetVisualDescendants().OfType<ObjectListSection>().Single().GetVisualDescendants().OfType<ObjectRow>()];

        public static Task<Panel_> OpenAsync(Func<EngineObject> create, double start) => OpenAsync([create], start);

        public static Task<Panel_> OpenAsync(params Func<EngineObject>[] creates) => OpenAsync(creates, 0);

        private static async Task<Panel_> OpenAsync(Func<EngineObject>[] creates, double start)
        {
            await TestReset.ResetShellAsync();
            (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("element-panel");
            for (int i = 0; i < creates.Length; i++)
                await TestShell.AddElementAsync(editor, creates[i], MediaTime.FromSeconds(start), MediaTime.FromSeconds(2), i);

            Element[] elements = [.. scene.Children.OrderBy(element => element.ZIndex.Value)];
            var selection = (IEditorSelection)editor.GetService(typeof(IEditorSelection))!;
            selection.Select(elements[0]);
            foreach (Element element in elements.Skip(1))
                selection.SelectedElements.Add(element);

            var tab = new ElementPropertyTabViewModel(editor);
            tab.Element.Value = elements[0];
            HeadlessTestHelpers.Settle();
            return new Panel_(editor, elements, tab);
        }

        public IEnumerable<string> FieldNames(int section)
            => ((FieldsSectionViewModel)Sections[section]).Fields.Cast<PropertyEditorViewModel>()
                .SelectMany(field => Parts(field) is { Length: > 0 } parts ? parts : [field])
                .Select(field => field.HeaderWithoutUnit);

        // The editors that show the properties of a row while they stand apart.
        private PropertyEditorViewModel[] Parts(PropertyEditorViewModel row)
            => row.EditedProperties.Count < 2 ? [] :
            [
                .. View.GetVisualDescendants().OfType<PropertyEditor>()
                    .Where(editor => editor.IsEffectivelyVisible)
                    .Select(editor => editor.DataContext)
                    .OfType<PropertyEditorViewModel>()
                    .Where(part => ReferenceEquals(part.PartOf, row)),
            ];

        // The control of the field that edits property.
        public PropertyEditor Field(IProperty property) => Field(Editor(property));

        public PropertyEditorViewModel Editor(IProperty property)
        {
            var found = (PropertyEditorViewModel)Tab.Items[0].Fields.Find(property.GetOwnerObject()!, property.Name)!;
            return View.GetVisualDescendants().OfType<PropertyEditor>()
                .Select(editor => editor.DataContext)
                .OfType<PropertyEditorViewModel>()
                .FirstOrDefault(vm => ReferenceEquals(vm.PartOf, found)
                    && vm.EngineProperties.Contains(property)
                    && FieldOrNull(vm)?.IsEffectivelyVisible == true)
                ?? found;
        }

        public void Type(IProperty property, string text) => Type(Editor(property), text);

        public void Type(PropertyEditorViewModel viewModel, string text)
            => Type(Field(FieldOrNull(viewModel) is null ? Parts(viewModel).FirstOrDefault() ?? viewModel : viewModel), text);

        // Types text into a field as the user does: a click on the field, the text, and Enter.
        public void Type(PropertyEditor field, string text)
        {
            HeadlessTestHelpers.Click(field);
            TextBox box = field.GetVisualDescendants().OfType<TextBox>().First();
            Assert.That(box.IsKeyboardFocusWithin, Is.True, "A click on the field edits its value.");
            box.SelectAll();
            Window.KeyTextInput(text);
            Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            HeadlessTestHelpers.Render(2);
            Assert.Multiple(() =>
            {
                Assert.That(box.IsKeyboardFocusWithin, Is.False, "Enter ends the edit.");
                Assert.That(History.HasPendingOperations, Is.False, "Enter makes the edit a step of the history.");
            });
        }

        // Until the fields have moved to where they belong, as a click goes to where one is drawn.
        public async Task RestAsync()
        {
            for (int i = 0; i < 25; i++)
            {
                HeadlessTestHelpers.Render();
                await Task.Delay(20);
            }
        }

        public void Dispose()
        {
            Window.Close();
            Tab.Dispose();
        }

        private PropertyEditor Field(PropertyEditorViewModel viewModel)
            => FieldOrNull(viewModel) ?? throw new InvalidOperationException($"No visible editor for {viewModel.Header}.");

        private PropertyEditor? FieldOrNull(PropertyEditorViewModel viewModel)
            => View.GetVisualDescendants().OfType<PropertyEditor>()
                .FirstOrDefault(editor => ReferenceEquals(editor.DataContext, viewModel) && editor.IsEffectivelyVisible);
    }
}
