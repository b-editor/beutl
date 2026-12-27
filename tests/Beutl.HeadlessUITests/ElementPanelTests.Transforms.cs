using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.PropertyEditors;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Language;
using Beutl.Media;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

// The transform of what is no drawable, such as a brush or an effect: it has the fields that say where a drawable is.
public sealed partial class ElementPanelTests
{
    [AvaloniaTest]
    public async Task The_transform_of_an_effect_has_the_fields_of_a_placement_and_is_made_by_the_first_edit()
    {
        var effect = new TransformEffect();
        using Panel_ panel = await Panel_.OpenAsync(() => With(effect));
        PlacementSection view = OpenEffect(panel).GetVisualDescendants().OfType<PlacementSection>().Single();
        var placement = (PlacementSectionViewModel)view.DataContext!;
        Assert.Multiple(() =>
        {
            Assert.That(placement.Fields.Cast<PropertyEditorViewModel>().Select(field => field.HeaderWithoutUnit),
                Is.EqualTo(panel.Placement.Fields.Cast<PropertyEditorViewModel>().Select(field => field.HeaderWithoutUnit)));
            Assert.That(view.FindControl<Grid>("header")!.IsVisible, Is.False, "The effect has the same name, right above.");
            Assert.That(view.FindControl<Button>("addButton")!.IsEffectivelyVisible, Is.True);
            Assert.That(effect.Transform.Value, Is.Null, "Showing an object does not change it.");
            Assert.That(panel.History.HasPendingOperations, Is.False);
        });

        int steps = panel.History.UndoCount;
        panel.Type((PropertyEditorViewModel)placement.Fields[0], "40");
        var translate = (TranslateTransform)Items(effect.Transform).Single();
        Assert.Multiple(() =>
        {
            Assert.That(translate.X.Value, Is.EqualTo(40));
            Assert.That(panel.History.UndoCount, Is.EqualTo(steps + 1));
            Assert.That(panel.Editor(translate.X), Is.SameAs(placement.Fields[0]));
            Assert.That(panel.Editor(effect.TransformOrigin), Is.SameAs(placement.Origin));
            Assert.That(panel.Editor(effect.ApplyToTarget).EngineProperties, Is.EqualTo(new[] { effect.ApplyToTarget }));
        });

        panel.History.Undo();
        Assert.That(effect.Transform.Value, Is.Null);
    }

    [AvaloniaTest]
    public async Task An_effect_goes_back_to_no_transform_in_one_step()
    {
        var effect = new TransformEffect { Transform = { Value = new TranslateTransform(40, 0) }, TransformOrigin = { Value = At(0, 0) } };
        using Panel_ panel = await Panel_.OpenAsync(() => With(effect));
        ObjectRow row = OpenEffect(panel);

        HeadlessTestHelpers.Click(row.FindControl<Button>("resetButton")!);
        Assert.That((effect.Transform.Value, effect.TransformOrigin.Value), Is.EqualTo(((Transform?)null, RelativePoint.Center)));

        panel.History.Undo();
        Assert.That((effect.Transform.Value is TranslateTransform, effect.TransformOrigin.Value), Is.EqualTo((true, At(0, 0))));
    }

    [AvaloniaTest]
    public async Task The_window_of_a_brush_has_the_fields_of_a_placement_for_its_transform()
    {
        LinearGradientBrush brush = WithStops(new LinearGradientBrush());
        using Panel_ panel = await Panel_.OpenAsync(() => Filled(brush));
        var window = new BrushWindow(panel);
        window.Click("DetailsButton");
        PlacementSection view = window.Presenter.GetVisualDescendants().OfType<PlacementSection>().Single();
        Assert.That(((PlacementSectionViewModel)view.DataContext!).Title, Is.EqualTo(GraphicsStrings.Transform));

        int steps = panel.History.UndoCount;
        panel.Type(window.Field(GraphicsStrings.Rotation), "30");
        panel.Type(window.Field(GraphicsStrings.Scale), "120");
        Assert.Multiple(() =>
        {
            Assert.That(Items(brush.Transform).Select(item => item switch
            {
                RotationTransform rotation => rotation.Rotation.Value,
                ScaleTransform scale => scale.Scale.Value,
                _ => 0,
            }), Is.EqualTo(new[] { 30f, 120f }));
            Assert.That(panel.History.UndoCount, Is.EqualTo(steps + 2));
            Assert.That(window.IsOpen, Is.True);
        });
    }

    // One that has none, or only one that is off, takes one with the edit, beside the other transforms that it has.
    [AvaloniaTest]
    [TestCase("none", "none")]
    [TestCase("translate", "none")]
    [TestCase("none", "translate")]
    [TestCase("skew", "translate")]
    [TestCase("none", "skew")]
    [TestCase("translate alone", "skew")]
    [TestCase("skew", "translate alone")]
    [TestCase("translate", "translate off")]
    [TestCase("translate off", "translate alone")]
    public async Task A_transform_that_an_element_lacks_joins_it_when_several_are_edited(string first, string second)
    {
        TransformEffect[] effects = [Moved(first), Moved(second)];
        using Panel_ panel = await Panel_.OpenAsync(() => With(effects[0]), () => With(effects[1]));
        var placement = (PlacementSectionViewModel)OpenEffect(panel).GetVisualDescendants().OfType<PlacementSection>().Single().DataContext!;
        EngineObject shown = panel.Object;
        IPropertyEditorContext[] fields = [.. placement.Fields];
        Assert.Multiple(() =>
        {
            Assert.That(fields, Has.Length.EqualTo(4));
            Assert.That(((PropertyEditorViewModel)fields[0]).ValueDifference.Value, StartOf(first) == StartOf(second) ? Is.Null : Is.Not.Null);
            Assert.That(((PropertyEditorViewModel)fields[1]).ValueDifference.Value, Is.Null);
            Assert.That(panel.History.HasPendingOperations, Is.False);
        });

        panel.Type(((Drawable)panel.Object).Opacity, "50");
        Assert.That(panel.Object, Is.SameAs(shown), "An edit of something else makes no new fields.");

        int steps = panel.History.UndoCount;
        panel.Type((PropertyEditorViewModel)fields[1], "40");
        Assert.Multiple(() =>
        {
            Assert.That(effects.Select(Position), Is.EqualTo(new[] { first, second }.Select(kind => (StartOf(kind), 40f))));
            Assert.That(effects.Select(effect => Items(effect.Transform).OfType<SkewTransform>().Count()),
                Is.EqualTo(new[] { first, second }.Select(kind => kind is "skew" ? 1 : 0)));
            Assert.That(effects.Select(effect => Items(effect.Transform).OfType<TranslateTransform>().Where(item => !item.IsEnabled.Value).Select(item => item.Y.Value)),
                Is.EqualTo(new[] { first, second }.Select(kind => kind is "translate off" ? new[] { 0f } : [])));
            Assert.That(effects.SelectMany(effect => Items(effect.Transform)).Select(item => item.Id.Value), Is.Unique);
            Assert.That(panel.History.UndoCount, Is.EqualTo(steps + 1));
            Assert.That(panel.Object, Is.SameAs(shown), "The panel goes on with what it shows.");
            Assert.That(placement.Fields, Is.EqualTo(fields));
        });

        panel.Type((PropertyEditorViewModel)fields[0], "7");
        Assert.That(effects.Select(Position), Is.All.EqualTo((7f, 40f)));

        panel.History.Undo();
        panel.History.Undo();
        Assert.That(effects.Select(effect => effect.Transform.Value?.GetType()), Is.EqualTo(new[] { first, second }.Select(kind => Moved(kind).Transform.Value?.GetType())));

        static float StartOf(string kind) => kind is "translate" or "translate alone" ? 10 : 0;

        static (float, float) Position(TransformEffect effect)
            => Items(effect.Transform).OfType<TranslateTransform>().Where(item => item.IsEnabled.Value).Select(item => (item.X.Value, item.Y.Value)).Single();
    }

    // A row edits the transform at its place in each element, and a field the one that moves the element.
    [AvaloniaTest]
    public async Task A_row_and_a_field_reach_the_transforms_they_stand_for_in_another_element()
    {
        TransformEffect[] effects = [Create(true), Create(false)];
        using Panel_ panel = await Panel_.OpenAsync(() => With(effects[0]), () => With(effects[1]));
        PlacementSection view = OpenEffect(panel).GetVisualDescendants().OfType<PlacementSection>().Single();
        var placement = (PlacementSectionViewModel)view.DataContext!;
        panel.Type((PropertyEditorViewModel)placement.Fields[1], "5");
        Assert.That(effects.Select(Heights), Is.EqualTo(new[] { "5, 0", "0, 5" }));

        int next = 6;
        foreach (ObjectRow row in view.GetVisualDescendants().OfType<ObjectRowList>().First().GetVisualDescendants().OfType<ObjectRow>().ToArray())
        {
            HeadlessTestHelpers.Click(row.FindControl<ToggleButton>("reorderHandle")!);
            await panel.RestAsync();
            panel.Type(row.GetVisualDescendants().OfType<PropertyEditor>().Where(field => field.IsEffectivelyVisible).ElementAt(1), $"{next++}");
        }

        Assert.That(effects.Select(Heights), Is.All.EqualTo("6, 7"));

        static string Heights(TransformEffect effect)
            => string.Join(", ", Items(effect.Transform).Select(item => ((TranslateTransform)item).Y.Value));

        static TransformEffect Create(bool isFirstOn) => new()
        {
            Transform =
            {
                Value = new TransformGroup
                {
                    Children = { new TranslateTransform(1, 0) { IsEnabled = { Value = isFirstOn } }, new TranslateTransform(2, 0) },
                },
            },
        };
    }

    // The fields go on to another transform once theirs is off, but its row still edits the same one in each element.
    [AvaloniaTest]
    public async Task A_transform_of_several_elements_is_turned_off_and_on_again_in_its_row()
    {
        TransformEffect[] effects = [Create(1), Create(2)];
        using Panel_ panel = await Panel_.OpenAsync(() => With(effects[0]), () => With(effects[1]));
        ObjectRowList rows = OpenEffect(panel).GetVisualDescendants().OfType<PlacementSection>().Single().GetVisualDescendants().OfType<ObjectRowList>().First();
        foreach (bool isOn in new[] { false, true })
        {
            HeadlessTestHelpers.Click(rows.GetVisualDescendants().OfType<ObjectRow>().First().FindControl<ToggleButton>("visibilityButton")!);
            HeadlessTestHelpers.Render(3);
            Assert.That(
                effects.Select(effect => string.Join(", ", Items(effect.Transform).Select(item => $"{item.GetType().Name} {item.IsEnabled.Value}"))),
                Is.All.EqualTo($"TranslateTransform {isOn}, SkewTransform True"));
        }

        Assert.That(effects.Select(effect => ((TranslateTransform)Items(effect.Transform)[0]).Y.Value), Is.EqualTo(new[] { 1f, 2f }));

        static TransformEffect Create(float y)
            => new() { Transform = { Value = new TransformGroup { Children = { new TranslateTransform(10, y), new SkewTransform(12, 0) } } } };
    }

    // A drag shows its values on the way, and each element takes the transform with the first of them.
    [AvaloniaTest]
    [TestCase("translate", "none")]
    [TestCase("none", "translate")]
    public async Task A_drag_adds_a_transform_once_and_nothing_when_it_is_given_up(string first, string second)
    {
        TransformEffect[] effects = [Moved(first), Moved(second)];
        using Panel_ panel = await Panel_.OpenAsync(() => With(effects[0]), () => With(effects[1]));
        var y = (NumberEditorViewModel<float>)Placement().Fields[1];
        int steps = panel.History.UndoCount;
        y.PreviewEdit(10, new ValueEditRequest());
        y.PreviewEdit(25, new ValueEditRequest());
        y.ConfirmEdit(0, 25);
        Assert.Multiple(() =>
        {
            Assert.That(effects.Select(effect => Items(effect.Transform).OfType<TranslateTransform>().Single().Y.Value), Is.All.EqualTo(25));
            Assert.That(panel.History.UndoCount, Is.EqualTo(steps + 1));
        });

        panel.History.Undo();
        HeadlessTestHelpers.Render(3);
        ((NumberEditorViewModel<float>)Placement().Fields[1]).PreviewEdit(10, new ValueEditRequest());
        panel.History.Rollback();
        HeadlessTestHelpers.Render(3);
        Assert.That(effects.Select(effect => effect.Transform.Value?.GetType()), Is.EqualTo(new[] { first, second }.Select(kind => Moved(kind).Transform.Value?.GetType())));

        panel.Type((PropertyEditorViewModel)Placement().Fields[1], "7");
        Assert.That(effects.Select(effect => Items(effect.Transform).OfType<TranslateTransform>().Single().Y.Value), Is.All.EqualTo(7));

        PlacementSectionViewModel Placement()
            => (PlacementSectionViewModel)OpenEffect(panel).GetVisualDescendants().OfType<PlacementSection>().Single().DataContext!;
    }

    [AvaloniaTest]
    [TestCase("none", "translate")]
    [TestCase("translate", "none")]
    public async Task What_the_plus_adds_leaves_each_of_several_elements_what_it_has(string first, string second)
    {
        TransformEffect[] effects = [Moved(first), Moved(second)];
        using Panel_ panel = await Panel_.OpenAsync(() => With(effects[0]), () => With(effects[1]));
        var placement = (PlacementSectionViewModel)OpenEffect(panel).GetVisualDescendants().OfType<PlacementSection>().Single().DataContext!;
        int steps = panel.History.UndoCount;

        placement.Transform.AddItem(KnownTransformType.Skew);
        Assert.Multiple(() =>
        {
            Assert.That(effects.Select(effect => string.Join(", ", Items(effect.Transform).Select(item => item.GetType().Name))),
                Is.EqualTo(new[] { first, second }.Select(kind => kind is "none" ? "SkewTransform" : "TranslateTransform, SkewTransform")));
            Assert.That(panel.History.UndoCount, Is.EqualTo(steps + 1));
        });
    }

    [AvaloniaTest]
    public async Task A_reference_to_another_transform_says_where_it_leads()
    {
        var target = new TranslateTransform(5, 5);
        var effect = new TransformEffect { Transform = { Value = new TransformPresenter() } };
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape
        {
            Transform = { Value = target },
            FilterEffect = { Value = new FilterEffectGroup { Children = { effect } } },
        });
        var placement = (PlacementSectionViewModel)OpenEffect(panel).GetVisualDescendants().OfType<PlacementSection>().Single().DataContext!;
        ReferenceEditor reference = panel.View.GetVisualDescendants().OfType<ReferenceEditor>().Single(editor => editor.IsEffectivelyVisible);
        Assert.That((reference.Header, reference.TargetName), Is.EqualTo((Strings.Brush_Reference, StatusStrings.None)));

        placement.Transform.SetTarget(target);
        HeadlessTestHelpers.Render(2);
        Assert.That(reference.TargetName, Is.EqualTo(CoreObjectHelper.GetDisplayName(target)));
    }

    // A field has a menu of its own, and what lies between the fields that of the whole transform.
    [AvaloniaTest]
    public async Task A_right_click_opens_the_menu_of_what_is_clicked_alone()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => With(new TransformEffect()));
        PlacementSection view = OpenEffect(panel).GetVisualDescendants().OfType<PlacementSection>().Single();
        PropertyEditor field = view.GetVisualDescendants().OfType<PropertyEditor>().First(editor => editor.IsEffectivelyVisible);
        HeadlessTestHelpers.Click(field, button: MouseButton.Right);
        HeadlessTestHelpers.Render(3);
        Assert.That(view.ContextFlyout!.IsOpen, Is.False);

        panel.Window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        HeadlessTestHelpers.Render(3);
        HeadlessTestHelpers.Click(view.FindControl<Button>("flipHorizontallyButton")!, button: MouseButton.Right);
        HeadlessTestHelpers.Render(3);
        Assert.That(view.ContextFlyout.IsOpen, Is.True);
    }

    [AvaloniaTest]
    public async Task The_movement_of_a_displacement_map_is_a_choice_with_its_fields_below()
    {
        var map = new DisplacementMapEffect();
        using Panel_ panel = await Panel_.OpenAsync(() => With(map));
        DisplacementMapTransformField field = OpenEffect(panel).GetVisualDescendants().OfType<DisplacementMapTransformField>().Single();
        ComboBox kinds = field.FindControl<ComboBox>("kinds")!;
        int steps = panel.History.UndoCount;

        kinds.SelectedIndex = 2;
        HeadlessTestHelpers.Render(3);
        Assert.Multiple(() =>
        {
            Assert.That(map.Transform.Value, Is.TypeOf<DisplacementMapScaleTransform>());
            Assert.That(panel.History.UndoCount, Is.EqualTo(steps + 1));
            Assert.That(Names(field), Does.Contain(GraphicsStrings.Scale));
        });

        map.Transform.Value = null;
        HeadlessTestHelpers.Render(3);
        Assert.Multiple(() =>
        {
            Assert.That(kinds.SelectedIndex, Is.EqualTo(-1));
            Assert.That(kinds.PlaceholderText, Is.EqualTo(StatusStrings.None));
            Assert.That(Names(field), Is.Empty);
        });
    }

    [AvaloniaTest]
    public async Task Movements_of_different_kinds_are_mixed_until_one_is_chosen()
    {
        var scale = new DisplacementMapScaleTransform { ScaleX = { Value = 150 } };
        DisplacementMapEffect[] maps =
        [
            new() { Transform = { Value = scale } },
            new() { Transform = { Value = new DisplacementMapTranslateTransform() } },
        ];
        using Panel_ panel = await Panel_.OpenAsync(() => With(maps[0]), () => With(maps[1]));
        DisplacementMapTransformField field = OpenEffect(panel).GetVisualDescendants().OfType<DisplacementMapTransformField>().Single();
        ComboBox kinds = field.FindControl<ComboBox>("kinds")!;
        Assert.Multiple(() =>
        {
            Assert.That(kinds.SelectedIndex, Is.EqualTo(-1));
            Assert.That(PropertyFieldPanel.GetMixedText(kinds), Is.EqualTo(Strings.PropertyPanel_Mixed));
            Assert.That(Names(field), Is.Empty);
        });

        int steps = panel.History.UndoCount;
        kinds.SelectedIndex = 2;
        HeadlessTestHelpers.Render(3);
        Assert.Multiple(() =>
        {
            Assert.That(maps.Select(map => map.Transform.Value), Is.All.TypeOf<DisplacementMapScaleTransform>());
            Assert.That(maps[0].Transform.Value, Is.SameAs(scale), "One of the kind already keeps what it is set to.");
            Assert.That(panel.History.UndoCount, Is.EqualTo(steps + 1));
        });
    }

    private static string[] Names(DisplacementMapTransformField field)
        => [.. field.GetVisualDescendants().OfType<PropertyEditor>().Where(editor => editor.IsEffectivelyVisible).Select(editor => editor.Header).OfType<string>()];

    private static RectShape With(FilterEffect effect)
        => new() { FilterEffect = { Value = new FilterEffectGroup { Children = { effect } } } };

    private static TransformEffect Moved(string kind) => new()
    {
        Transform =
        {
            Value = kind switch
            {
                "translate" => new TransformGroup { Children = { new TranslateTransform(10, 0) } },
                "translate alone" => new TranslateTransform(10, 0),
                "translate off" => new TransformGroup { Children = { new TranslateTransform(3, 0) { IsEnabled = { Value = false } } } },
                "skew" => new SkewTransform(12, 0),
                _ => null,
            },
        },
    };

    // What the transform consists of.
    private static IReadOnlyList<Transform> Items(IProperty<Transform?> property)
        => property.Value switch
        {
            TransformGroup group => group.Children,
            { } single => [single],
            null => [],
        };

    // Opens the row of the only effect.
    private static ObjectRow OpenEffect(Panel_ panel)
    {
        ObjectRow row = panel.EffectRows.Single();
        var viewModel = (FilterEffectEditorViewModel)row.DataContext!;
        if (!viewModel.IsExpanded.Value) HeadlessTestHelpers.Click(row.FindControl<ToggleButton>("reorderHandle")!);
        HeadlessTestHelpers.Render(4);
        return row;
    }
}
