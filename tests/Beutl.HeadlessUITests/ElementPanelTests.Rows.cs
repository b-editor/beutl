using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Audio;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.CurvesProperties.ViewModels;
using Beutl.Editor.Components.CurvesProperties.Views;
using Beutl.Editor.Components.CurvesTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Components.SoundPannerProperties.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.IO;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

// The rows of effects, the menus and links of the fields, and what the panel does with objects that are off or missing.
public sealed partial class ElementPanelTests
{
    [AvaloniaTest]
    public async Task The_eye_of_the_head_covers_the_only_object_of_an_element()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        ToggleButton eye = panel.View.GetVisualDescendants().OfType<ElementHeadView>().Single().FindControl<ToggleButton>("visibilityButton")!;
        panel.Object.IsEnabled.Value = false;
        HeadlessTestHelpers.Render(2);
        Assert.That(eye.IsChecked, Is.False, "Nothing of the element shows.");

        HeadlessTestHelpers.Click(eye);
        Assert.That((panel.Element.IsEnabled.Value, panel.Object.IsEnabled.Value, eye.IsChecked), Is.EqualTo((true, true, (bool?)true)));

        HeadlessTestHelpers.Click(eye);
        Assert.That((panel.Element.IsEnabled.Value, panel.Object.IsEnabled.Value, eye.IsChecked), Is.EqualTo((false, true, (bool?)false)));
    }

    [AvaloniaTest]
    public async Task A_reset_covers_an_editor_of_several_properties_and_is_not_offered_for_a_group()
    {
        var grading = new ColorGrading { Contrast = { Value = 30 } };
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape
        {
            FilterEffect = { Value = new FilterEffectGroup { Children = { grading, new FilterEffectGroup { Children = { new Blur() } } } } },
        });
        ObjectRow[] rows = [panel.EffectRows[0], panel.EffectRows[1]];
        foreach (ObjectRow row in rows)
            ((FilterEffectEditorViewModel)row.DataContext!).IsExpanded.Value = true;
        HeadlessTestHelpers.Render(4);
        Button[] resets = [.. rows.Select(row => row.FindControl<Button>("resetButton")!)];
        Assert.That(resets.Select(button => button.IsVisible), Is.EqualTo(new[] { true, false }));

        HeadlessTestHelpers.Click(resets[0]);
        Assert.That(grading.Contrast.Value, Is.EqualTo(grading.Contrast.DefaultValue));
        panel.History.Undo();
        Assert.That(grading.Contrast.Value, Is.EqualTo(30));
    }

    [AvaloniaTest]
    public async Task An_opened_effect_is_still_open_after_the_element_was_not_shown()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape
        {
            FilterEffect = { Value = new FilterEffectGroup { Children = { new DropShadow(), new Blur() } } },
        });
        // The editor has a tab of its own for the element. An automatic save would keep the rows as they are there.
        panel.EditorContext.CloseToolTab(panel.EditorContext.FindToolTab<ElementPropertyTabViewModel>()!);
        ((FilterEffectEditorViewModel)panel.EffectRows[1].DataContext!).IsExpanded.Value = true;

        panel.Tab.Element.Value = null;
        HeadlessTestHelpers.Render(2);
        panel.Tab.Element.Value = panel.Element;
        HeadlessTestHelpers.Render(4);
        Assert.That(panel.EffectRows.Select(row => ((FilterEffectEditorViewModel)row.DataContext!).IsExpanded.Value),
            Is.EqualTo(new[] { false, true }));
    }

    [AvaloniaTest]
    public async Task A_field_that_is_no_property_editor_has_the_menu_of_its_property_as_well()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape { FilterEffect = { Value = new MeshWarp() } });
        ((FilterEffectEditorViewModel)panel.EffectRows[0].DataContext!).IsExpanded.Value = true;
        HeadlessTestHelpers.Render(4);
        MeshWarpGridEditor field = panel.View.GetVisualDescendants().OfType<MeshWarpGridEditor>().Single();
        PropertyEditorMenu menu = field.GetVisualDescendants().OfType<PropertyEditorMenu>().Single(part => part.IsField);
        Assert.That(menu.DataContext, Is.InstanceOf<PropertyEditorViewModel>().And.SameAs(field.DataContext));
    }

    [AvaloniaTest]
    public async Task A_file_can_be_the_target_of_a_link_and_a_transform_that_is_not_there_cannot()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new SourceImage());
        var image = (SourceImage)panel.Object;
        panel.Transforms.Remove(panel.Transforms.OfType<ScaleTransform>().Single());
        panel.History.Commit("test setup");
        HeadlessTestHelpers.Render(2);
        Assert.That(panel.Field(image.Source).FindAncestorOfType<PropertyLinkRow>(), Is.Not.Null);

        var selection = (IPropertyLinkSelection)panel.EditorContext.GetService(typeof(IPropertyLinkSelection))!;
        PropertyEditorViewModel scale = ScaleField();
        selection.BeginLinkSelection(panel.Editor(image.Opacity));
        Assert.That(selection.CanLinkTo(scale), Is.False);
        selection.CancelLinkSelection();

        ((PropertyEditorViewModel<float>)scale).SetValue(100, 50);
        HeadlessTestHelpers.Render(2);
        selection.BeginLinkSelection(panel.Editor(image.Opacity));
        Assert.That(selection.CanLinkTo(ScaleField()), Is.True, "The first edit has put it into the scene.");
        selection.CancelLinkSelection();

        PropertyEditorViewModel ScaleField()
            => panel.Placement.Fields.OfType<PropertyEditorViewModel>()
                .Single(field => field.EngineProperties is [{ Name: nameof(ScaleTransform.Scale) }]);
    }

    [AvaloniaTest]
    public async Task A_stroke_is_as_thick_in_its_field_as_at_the_playhead()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape { Pen = { Value = new Pen { Thickness = { Value = 1 } } } });
        var shape = (RectShape)panel.Object;
        Animate(shape.Pen.Value!.Thickness, (0, 2), (2, 10));
        panel.Clock.Seek(MediaTime.FromSeconds(1));
        HeadlessTestHelpers.Render(2);
        Assert.That(((PenEditorViewModel)panel.Editor(shape.Pen)).ThicknessText.Value, Is.EqualTo("6"));
    }

    [AvaloniaTest]
    public async Task What_replaces_a_property_of_a_section_is_revealed_in_the_panel()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        foreach (string property in new[] { nameof(Drawable.FilterEffect), nameof(Drawable.Transform) })
        {
            Assert.That(panel.Tab.Reveal(panel.Object, property), Is.True);
            Assert.That(panel.Tab.ShowsAllProperties.Value, Is.False, property);
        }
    }

    [AvaloniaTest]
    public async Task Files_that_differ_are_mixed_and_an_object_only_one_element_has_is_left_out()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new SourceImage(), () => new SourceImage());
        ImageSource?[] sources = [Read<ImageSource>(FilePath("a.png")), Read<ImageSource>(FilePath("a.png")), Read<ImageSource>(FilePath("b.png"))];
        for (int i = 0; i < 2; i++)
            ((SourceImage)panel.Elements[i].Objects[0]).Source.Value = sources[i];
        panel.Tab.MultipleElements.Value!.Refresh();
        HeadlessTestHelpers.Render(2);
        PropertyEditor field = panel.Field(((SourceImage)panel.Object).Source);
        Assert.That(PropertyFieldPanel.GetMixedText(field), Is.Null);

        ((SourceImage)panel.Elements[1].Objects[0]).Source.Value = sources[2];
        panel.Tab.MultipleElements.Value!.Refresh();
        HeadlessTestHelpers.Render(2);
        Assert.That(PropertyFieldPanel.GetMixedText(panel.Field(((SourceImage)panel.Object).Source)), Is.EqualTo(Strings.PropertyPanel_Mixed));

        panel.Elements[0].AddObject(new RectShape());
        panel.Tab.MultipleElements.Value!.Refresh();
        HeadlessTestHelpers.Render(4);
        Assert.That(panel.View.GetVisualDescendants().OfType<ObjectFieldsView>().Count(view => view.IsEffectivelyVisible), Is.EqualTo(1));

        static string FilePath(string name) => Path.Combine(Path.GetTempPath(), name);
    }

    [AvaloniaTest]
    public async Task A_section_whose_objects_are_all_off_says_so_and_turns_them_on()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape { FilterEffect = { Value = new FilterEffectGroup { Children = { new Blur() } } } });
        var shape = (RectShape)panel.Object;
        foreach ((Control section, EngineObject group) in new (Control, EngineObject)[]
                 {
                     (panel.View.GetVisualDescendants().OfType<PlacementSection>().Single(), shape.Transform.Value!),
                     (panel.View.GetVisualDescendants().OfType<ObjectListSection>().Single(), shape.FilterEffect.Value!),
                 })
        {
            ToggleButton button = section.FindControl<ToggleButton>("groupVisibilityButton")!;
            Assert.That(button.IsVisible, Is.False);
            group.IsEnabled.Value = false;
            panel.History.Commit("test setup");
            HeadlessTestHelpers.Render(2);
            Assert.That((button.IsVisible, button.IsChecked), Is.EqualTo((true, (bool?)false)));

            HeadlessTestHelpers.Click(button);
            HeadlessTestHelpers.Render(2);
            Assert.That((group.IsEnabled.Value, button.IsVisible), Is.EqualTo((true, false)));
            panel.History.Undo();
            Assert.That(group.IsEnabled.Value, Is.False);
            group.IsEnabled.Value = true;
            HeadlessTestHelpers.Render(2);
        }
    }

    [AvaloniaTest]
    public async Task Effects_of_another_element_are_locked_with_that_one()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        var followed = new FilterEffectGroup { Children = { new Blur() }, IsEnabled = { Value = false } };
        await TestShell.AddElementAsync(
            panel.EditorContext, () => new RectShape { FilterEffect = { Value = followed } }, MediaTime.Zero, MediaTime.FromSeconds(2), 1);
        Element other = panel.EditorContext.Scene.Children.Single(element => element != panel.Element);
        ((RectShape)panel.Object).FilterEffect.Expression = new ReferenceExpression<FilterEffect?>(followed.Id.Value);
        HeadlessTestHelpers.Render(2);
        ToggleButton button = panel.View.GetVisualDescendants().OfType<ObjectListSection>().Single().FindControl<ToggleButton>("groupVisibilityButton")!;
        Assert.That((button.IsVisible, button.IsEnabled), Is.EqualTo((true, true)));

        other.IsLocked.Value = true;
        HeadlessTestHelpers.Render(2);
        Assert.That(button.IsEnabled, Is.False);
        ((FilterEffectEditorViewModel)button.DataContext!).IsEnabled.Value = true;
        Assert.That((followed.IsEnabled.Value, button.IsChecked), Is.EqualTo((false, (bool?)false)));

        other.IsLocked.Value = false;
        HeadlessTestHelpers.Render(2);
        Assert.That(button.IsVisible, Is.True);
        HeadlessTestHelpers.Click(button);
        Assert.That(followed.IsEnabled.Value, Is.True);
    }

    [AvaloniaTest]
    [TestCase(8, false)]
    [TestCase(4, true)]
    public async Task A_size_that_differs_between_elements_is_one_number_where_both_of_its_numbers_differ(float width, bool isOne)
    {
        using Panel_ panel = await Panel_.OpenAsync(() => Shape(8, 8), () => Shape(width, 4));
        ((FilterEffectEditorViewModel)panel.EffectRows[0].DataContext!).IsExpanded.Value = true;
        HeadlessTestHelpers.Render(4);
        var sigma = (VectorEditorBase)panel.Field(((Blur)((RectShape)panel.Object).FilterEffect.Value!).Sigma);
        Assert.That(sigma.IsUniformValue, Is.EqualTo(isOne));

        static RectShape Shape(float width, float height)
            => new() { FilterEffect = { Value = new Blur { Sigma = { Value = new Beutl.Graphics.Size(width, height) } } } };
    }

    [AvaloniaTest]
    public async Task A_row_that_the_search_hides_is_shown_when_it_is_asked_for()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        panel.Tab.ShowsAllProperties.Value = true;
        panel.Tab.SearchInput.Value = GraphicsStrings.Opacity;
        HeadlessTestHelpers.Render(2);
        EngineObjectPropertyView list = panel.View.GetVisualDescendants().OfType<EngineObjectPropertyView>().Single();
        Assert.That(panel.Tab.Reveal(panel.Object, nameof(RectShape.Opacity)), Is.True);
        HeadlessTestHelpers.Render(2);
        Assert.That(VisibleRows(), Is.EqualTo(1), "The search stays while it finds what is asked for.");

        Assert.That(panel.Tab.Reveal(panel.Object, nameof(RectShape.Width)), Is.True);
        HeadlessTestHelpers.Render(2);
        Assert.That(VisibleRows(), Is.GreaterThan(1));

        int VisibleRows() => list.propertiesList.GetRealizedContainers().Count(row => row.IsVisible);
    }

    // Its own would show nowhere.
    [AvaloniaTest]
    public async Task An_object_that_follows_the_transform_of_another_is_placed_by_that_one()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        var followed = new TranslateTransform(30, 40);
        await TestShell.AddElementAsync(
            panel.EditorContext, () => new RectShape { Transform = { Value = followed } }, MediaTime.Zero, MediaTime.FromSeconds(2), 1);
        Element other = panel.EditorContext.Scene.Children.Single(element => element != panel.Element);
        Transform[] own = [.. panel.Transforms];
        Assert.That(Shown(), Is.EquivalentTo(own));

        IExpressionProperty<Transform?> transform = ((RectShape)panel.Object).Transform;
        transform.Expression = new ReferenceExpression<Transform?>(followed.Id.Value);
        HeadlessTestHelpers.Render(2);
        Assert.That(Shown(), Is.EqualTo(new[] { followed }), "What the other lacks is not added to it.");
        panel.Type((PropertyEditorViewModel)panel.Placement.Fields[0], "55");
        Assert.That((followed.X.Value, own.OfType<TranslateTransform>().Single().X.Value), Is.EqualTo((55f, 0f)));

        foreach (Element element in new[] { other, panel.Element })
        {
            element.IsLocked.Value = true;
            Assert.That(CanEdit(), Is.False);
            element.IsLocked.Value = false;
            Assert.That(CanEdit(), Is.True);
        }

        transform.Expression = null;
        HeadlessTestHelpers.Render(2);
        Assert.That(Shown(), Is.EquivalentTo(own));

        bool CanEdit() => panel.Placement.CanEditFields.Value && ((PropertyEditorViewModel)panel.Placement.Fields[0]).CanEdit.Value;

        IEnumerable<CoreObject?> Shown()
            => panel.Placement.Fields.Cast<PropertyEditorViewModel>().SelectMany(field => field.EngineProperties).Select(property => property.GetOwnerObject()).Distinct();
    }

    [AvaloniaTest]
    public async Task A_search_finds_a_property_in_an_editor_of_several()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new SourceSound());
        EngineObjectPropertyViewModel item = panel.Tab.Items[0];
        Assert.That(item.FindRows(AudioStrings.Sound_SurroundPan), Is.EqualTo(new[] { item.Properties.OfType<SoundPannerViewModel>().Single() }));
    }

    [AvaloniaTest]
    public async Task The_blend_modes_start_with_the_normal_one_and_go_by_what_they_do()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        var drawable = (Drawable)panel.Object;
        var editor = (EnumEditorViewModel<BlendMode>)panel.Editor(drawable.BlendMode);
        var choices = (EnumEditor)panel.Field(drawable.BlendMode);
        Assert.Multiple(() =>
        {
            Assert.That(choices.SelectedIndex, Is.Zero);
            Assert.That(choices.Items!.Take(4).Select(item => item.DisplayName), Is.EqualTo(new[]
            {
                GraphicsStrings.BlendMode_SrcOver, GraphicsStrings.BlendMode_Darken, GraphicsStrings.BlendMode_Multiply,
                GraphicsStrings.BlendMode_ColorBurn,
            }));
        });

        editor.ConfirmEdit(0, 2);
        HeadlessTestHelpers.Render(2);
        Assert.That(drawable.BlendMode.Value, Is.EqualTo(BlendMode.Multiply));
        Assert.That(choices.SelectedIndex, Is.EqualTo(2));
    }

    [AvaloniaTest]
    public async Task The_history_names_the_setting_that_an_edit_changed()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        var drawable = (Drawable)panel.Object;
        panel.Type(drawable.Opacity, "50");
        Assert.That(panel.History.PeekUndo()!.DisplayName, Is.EqualTo(string.Format(CommandNames.EditPropertyFormat, GraphicsStrings.Opacity)));

        ((EnumEditorViewModel<BlendMode>)panel.Editor(drawable.BlendMode)).ConfirmEdit(0, 2);
        Assert.That(panel.History.PeekUndo()!.DisplayName, Is.EqualTo(string.Format(CommandNames.EditPropertyFormat, GraphicsStrings.Drawable_BlendMode)));
    }

    [AvaloniaTest]
    public async Task Numbers_in_a_table_have_their_unit_after_the_name()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new Beutl.Graphics3D.Primitives.Cube3D());
        var cube = (Beutl.Graphics3D.Object3D)panel.Object;
        Assert.Multiple(() =>
        {
            Assert.That(panel.Field(cube.Position).Header, Is.EqualTo(GraphicsStrings.Position));
            Assert.That(panel.Field(cube.Rotation).Header, Is.EqualTo($"{GraphicsStrings.Rotation} (°)"));
            Assert.That(panel.Field(cube.Scale).Header, Is.EqualTo($"{GraphicsStrings.Scale} (×)"));
        });
    }

    [AvaloniaTest]
    public async Task The_curves_effect_names_only_the_curves_that_are_not_straight()
    {
        using Panel_ panel = await Panel_.OpenAsync(
            () => new RectShape { FilterEffect = { Value = new FilterEffectGroup { Children = { new Curves() } } } });
        var curves = (Curves)((FilterEffectGroup)((Drawable)panel.Object).FilterEffect.Value!).Children[0];
        ((FilterEffectEditorViewModel)panel.EffectRows[0].DataContext!).IsExpanded.Value = true;
        HeadlessTestHelpers.Render(4);
        var editor = panel.View.GetVisualDescendants().OfType<CurvesPropertiesEditor>().Single();
        Assert.That(Shown(), Is.Empty);

        curves.HueVsHue.Value = new CurveMap([new CurveControlPoint(0, 0.5f), new CurveControlPoint(0.5f, 0.8f), new CurveControlPoint(1, 0.5f)]);
        curves.RedCurve.Value = new CurveMap([new CurveControlPoint(0, 0.1f), new CurveControlPoint(1, 1)]);
        Assert.That(Shown(), Is.EqualTo(new[] { GraphicsStrings.Curves_RedCurve, GraphicsStrings.Curves_HueVsHue }));

        ClickRow(editor.GetVisualDescendants().OfType<CurveMapEditor>().Last());
        var tab = panel.EditorContext.FindToolTab<CurvesTabViewModel>()!;
        Assert.That((tab.Effect.Value, tab.SelectedGroup.Value), Is.EqualTo((curves, CurveGroup.HueVsHue)));
        ClickRow(editor.GetVisualDescendants().OfType<CurveMapEditor>().First());
        Assert.That((tab.SelectedGroup.Value, tab.SelectedChannel.Value), Is.EqualTo((CurveGroup.Custom, CustomCurveChannel.Red)));

        // The row above them opens the tab for the whole effect.
        panel.EditorContext.CloseToolTab(tab);
        ClickRow(editor);
        Assert.That(panel.EditorContext.FindToolTab<CurvesTabViewModel>()!.Effect.Value, Is.SameAs(curves));

        var viewModel = (CurvesPropertiesViewModel)editor.DataContext!;
        ((PropertyEditorViewModel)viewModel.Adjusted[0]).Reset();
        Assert.That(Shown(), Is.EqualTo(new[] { GraphicsStrings.Curves_HueVsHue }));

        static void ClickRow(Control row)
        {
            HeadlessTestHelpers.Click(row.GetVisualDescendants().OfType<Button>().First(button => button.IsEffectivelyVisible));
            HeadlessTestHelpers.Settle();
        }

        string[] Shown()
        {
            HeadlessTestHelpers.Render(4);
            return [.. editor.GetVisualDescendants().OfType<CurveMapEditor>().Select(row => ((PropertyEditorViewModel)row.DataContext!).HeaderWithoutUnit)];
        }
    }

    private static T Read<T>(string path)
        where T : IFileSource, new()
    {
        var source = new T();
        source.ReadFrom(new Uri(path));
        return source;
    }
}
