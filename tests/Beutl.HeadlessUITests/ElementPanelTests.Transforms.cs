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
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;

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
            Assert.That(panel.Editor(translate.X).PartOf, Is.SameAs(placement.Fields[0]));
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
            Assert.That(fields, Has.Length.EqualTo(3));
            Assert.That(Nested(panel, fields[0], 0).ValueDifference.Value, StartOf(first) == StartOf(second) ? Is.Null : Is.Not.Null);
            Assert.That(Nested(panel, fields[0], 1).ValueDifference.Value, Is.Null);
            Assert.That(panel.History.HasPendingOperations, Is.False);
        });

        panel.Type(((Drawable)panel.Object).Opacity, "50");
        Assert.That(panel.Object, Is.SameAs(shown), "An edit of something else makes no new fields.");

        int steps = panel.History.UndoCount;
        var position = (CombinedEditorViewModel<float, Graphics.Point, (float, float)>)fields[0];
        panel.Type(Nested(panel, position, 1), "40");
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

        panel.Type(Nested(panel, position, 0), "7");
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
        panel.Type(Nested(panel, placement.Fields[0], 1), "5");
        Assert.That(effects.Select(Heights), Is.EqualTo(new[] { "5, 0", "0, 5" }));

        ObjectRow row = view.GetVisualDescendants().OfType<ObjectRow>().Single();
        HeadlessTestHelpers.Click(row.FindControl<ToggleButton>("reorderHandle")!);
        await panel.RestAsync();
        panel.Type(row.GetVisualDescendants().OfType<PropertyEditor>().Where(field => field.IsEffectivelyVisible).ElementAt(1), "7");
        Assert.That(effects.Select(Heights), Is.EqualTo(new[] { "5, 7", "0, 7" }));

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

    // The fields go on to another transform once theirs is off, and it has a row that turns it on again in each element.
    [AvaloniaTest]
    public async Task A_transform_of_several_elements_is_turned_off_and_on_again_in_its_row()
    {
        TransformEffect[] effects = [Create(1), Create(2)];
        using Panel_ panel = await Panel_.OpenAsync(() => With(effects[0]), () => With(effects[1]));
        PlacementSection view = OpenEffect(panel).GetVisualDescendants().OfType<PlacementSection>().Single();
        foreach (bool isOn in new[] { true, false })
        {
            HeadlessTestHelpers.Click(view.GetVisualDescendants().OfType<ObjectRow>().Single().FindControl<ToggleButton>("visibilityButton")!);
            HeadlessTestHelpers.Render(3);
            Assert.That(
                effects.Select(effect => string.Join(", ", Items(effect.Transform).Select(item => item.IsEnabled.Value))),
                Is.All.EqualTo($"True, {isOn}"));
        }

        Assert.That(effects.Select(effect => ((TranslateTransform)Items(effect.Transform)[1]).Y.Value), Is.EqualTo(new[] { 1f, 2f }));

        static TransformEffect Create(float y) => new()
        {
            Transform =
            {
                Value = new TransformGroup
                {
                    Children = { new TranslateTransform(5, 0), new TranslateTransform(10, y) { IsEnabled = { Value = false } } },
                },
            },
        };
    }

    // A drag shows its values on the way, and each element takes the transform with the first of them.
    [AvaloniaTest]
    [TestCase("translate", "none")]
    [TestCase("none", "translate")]
    public async Task A_drag_adds_a_transform_once_and_nothing_when_it_is_given_up(string first, string second)
    {
        TransformEffect[] effects = [Moved(first), Moved(second)];
        using Panel_ panel = await Panel_.OpenAsync(() => With(effects[0]), () => With(effects[1]));
        var y = (NumberEditorViewModel<float>)Nested(panel, Placement().Fields[0], 1);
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
        ((NumberEditorViewModel<float>)Nested(panel, Placement().Fields[0], 1)).PreviewEdit(10, new ValueEditRequest());
        panel.History.Rollback();
        HeadlessTestHelpers.Render(3);
        Assert.That(effects.Select(effect => effect.Transform.Value?.GetType()), Is.EqualTo(new[] { first, second }.Select(kind => Moved(kind).Transform.Value?.GetType())));

        panel.Type(Nested(panel, Placement().Fields[0], 1), "7");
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

    // The editor that shows one property of a row whose properties stand apart.
    private static PropertyEditorViewModel Nested(Panel_ panel, IPropertyEditorContext row, int index)
        => panel.View.GetVisualDescendants().OfType<PropertyEditor>()
            .Where(field => field.IsEffectivelyVisible)
            .Select(field => field.DataContext)
            .OfType<PropertyEditorViewModel>()
            .Where(editor => ReferenceEquals(editor.PartOf, row))
            .ElementAt(index);

    // The first of each kind has fields, and only what these do not show has a row, where it stands in the list.
    [AvaloniaTest]
    [TestCase("TRS", "P S R")]
    [TestCase("TSR", "P R S", Description = "Other than the usual order, so it looks different.")]
    [TestCase("TRSK", "P S R K")]
    [TestCase("TRSD", "P S R D C Depth")]
    [TestCase("TTRS", "P [T] S R")]
    [TestCase("TRST", "P S R | [T]")]
    [TestCase("RST", "S R P")]
    [TestCase("tTRS", "[T] P S R")]
    [TestCase("KTRS", "K P S R")]
    [TestCase("TRSGKk", "P S R [G] K | [K]")]
    [TestCase("K", "P S R K")]
    [TestCase("TRKS", "P R K S")]
    public async Task The_transforms_stand_in_the_order_of_the_list(string list, string expected)
    {
        using Panel_ panel = await Panel_.OpenAsync(() => Listing(list));
        string shown = string.Join(' ', panel.Placement.Items.Select(Describe));
        Assert.That(shown.TrimEnd('|', ' '), Is.EqualTo(expected));
        Assert.That(panel.View.GetVisualDescendants().OfType<PlacementSection>().Single().GetVisualDescendants().OfType<ObjectRow>()
            .Count(row => row.IsEffectivelyVisible), Is.EqualTo(expected.Count(c => c == '[')));
        Assert.That(panel.History.HasPendingOperations, Is.False, "Showing an object does not change it.");

        static string Describe(object item) => item switch
        {
            PlacementSectionViewModel => "|",
            ListItemEditorViewModel<Transform> row => $"[{char.ToUpperInvariant(Letter(row.ItemAccessor.GetValue()!))}]",
            PropertyEditorViewModel field => field.EngineProperties[0].Name switch
            {
                nameof(TranslateTransform.X) => "P",
                nameof(ScaleTransform.Scale) => "S",
                nameof(RotationTransform.Rotation) => "R",
                nameof(SkewTransform.SkewX) => "K",
                nameof(Rotation3DTransform.RotationX) => "D",
                nameof(Rotation3DTransform.CenterX) => "C",
                var name => name,
            },
            _ => item.GetType().Name,
        };
    }

    // index is that of the unit before which the transform is put, as the panel shows them.
    [AvaloniaTest]
    [TestCase("TRSK", 'K', 0, "KTRS")]
    [TestCase("TRSK", 'K', 1, "TKRS")]
    [TestCase("TRSK", 'K', 2, "TSKR", Description = "Between the scale and the rotation, which then apply as they look.")]
    [TestCase("TRSK", 'R', 1, "TSRK", Description = "To the other side of the scale.")]
    [TestCase("TRSK", 'S', 3, "TSRK", Description = "To the other side of the rotation.")]
    [TestCase("TRSK", 'R', 4, "TSKR")]
    [TestCase("TRSK", 'T', 4, "RSKT")]
    [TestCase("TRSGK", 'K', 2, "TSKRG")]
    [TestCase("RTS", 'T', 3, "RST", Description = "The others keep their order.")]
    [TestCase("TRSK", 'K', 3, "TRSK")]
    [TestCase("TRSK", 'K', 4, "TRSK")]
    public async Task A_transform_is_moved_in_one_step(string list, char moved, int index, string expected)
    {
        using Panel_ panel = await Panel_.OpenAsync(() => Listing(list));
        int steps = panel.History.UndoCount;
        panel.Placement.Move(panel.Transforms.Single(transform => Letter(transform) == moved), index);
        HeadlessTestHelpers.Render(2);
        Assert.Multiple(() =>
        {
            Assert.That(List(), Is.EqualTo(expected));
            Assert.That(panel.History.UndoCount, Is.EqualTo(steps + (list == expected ? 0 : 1)));
        });

        if (list != expected) panel.History.Undo();
        Assert.That(List(), Is.EqualTo(list));

        string List() => string.Concat(panel.Transforms.Select(Letter));
    }

    [AvaloniaTest]
    public async Task A_grip_beside_the_fields_under_the_pointer_moves_their_transform()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => Listing("TRSKT"));
        await panel.RestAsync();
        PlacementSection view = panel.View.GetVisualDescendants().OfType<PlacementSection>().Single();
        Border grip = view.GetVisualDescendants().OfType<Avalonia.Controls.Border>().Single(border => border.Name == "transformGrip");
        PropertyEditor[] fields = [.. view.GetVisualDescendants().OfType<PropertyEditor>().Where(field => field.IsEffectivelyVisible)];
        Avalonia.Rect[] places = [.. fields.Select(PlaceOf)];
        Assert.That(grip.IsVisible, Is.False);

        // The second field of the skew, whose grip is beside the first.
        var skew = panel.Transforms.OfType<SkewTransform>().Single();
        PropertyEditor first = panel.Field(skew.SkewX);
        panel.Window.MouseMove(HeadlessTestHelpers.Center(panel.Field(skew.SkewY), panel.Window));
        HeadlessTestHelpers.Render(2);
        Assert.Multiple(() =>
        {
            Assert.That(grip.IsVisible, Is.True);
            Assert.That(PlaceOf(grip).Left, Is.EqualTo(PlaceOf(first).Left - 8).Within(0.5));
            Assert.That(PlaceOf(grip).Center.Y, Is.EqualTo(PlaceOf(first).Center.Y).Within(0.5));
            Assert.That(fields.Select(PlaceOf), Is.EqualTo(places), "It takes no room.");
        });

        Avalonia.Point start = HeadlessTestHelpers.Center(grip, panel.Window);
        Avalonia.Point end = start.WithY(PlaceOf(fields[0]).Top - 2);
        int steps = panel.History.UndoCount;
        Press();
        panel.Window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        panel.Window.MouseUp(end, MouseButton.Left);
        HeadlessTestHelpers.Render(2);
        Assert.That((panel.Transforms.IndexOf(skew), panel.History.UndoCount), Is.EqualTo((3, steps)), "Escape gives the drag up.");

        panel.Window.MouseMove(HeadlessTestHelpers.Center(first, panel.Window));
        HeadlessTestHelpers.Render(2);
        Press();
        panel.Window.MouseUp(end, MouseButton.Left);
        await panel.RestAsync();
        Assert.Multiple(() =>
        {
            Assert.That((panel.Transforms.IndexOf(skew), panel.History.UndoCount), Is.EqualTo((0, steps + 1)));
            Assert.That(PlaceOf(panel.Field(skew.SkewX)).Top, Is.EqualTo(places[0].Top).Within(0.5));
        });

        // The row of the second movement is dragged by its heading, which stays shut.
        ObjectRow row = view.GetVisualDescendants().OfType<ObjectRow>().Single();
        Transform second = panel.Transforms[^1];
        start = Avalonia.VisualExtensions.TranslatePoint(row.FindControl<ToggleButton>("reorderHandle")!, new Avalonia.Point(60, 15), panel.Window)!.Value;
        end = start.WithY(places[0].Top - 2);
        Press();
        panel.Window.MouseUp(end, MouseButton.Left);
        await panel.RestAsync();
        Assert.Multiple(() =>
        {
            Assert.That(panel.Transforms[0], Is.SameAs(second));
            Assert.That(((TransformEditorViewModel)view.GetVisualDescendants().OfType<ObjectRow>().Single().DataContext!).IsExpanded.Value, Is.False);
        });

        void Press()
        {
            panel.Window.MouseMove(start);
            panel.Window.MouseDown(start, MouseButton.Left);
            panel.Window.MouseMove(start.WithY(start.Y - 8), RawInputModifiers.LeftMouseButton);
            panel.Window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        }

        Avalonia.Rect PlaceOf(Control control) => new(Avalonia.VisualExtensions.TranslatePoint(control, default, panel.Window)!.Value, control.Bounds.Size);
    }

    [AvaloniaTest]
    [TestCase("TRSK", 'K')]
    [TestCase("TRSK", 'T')]
    [TestCase("K", 'K')]
    public async Task The_menu_of_a_grip_turns_its_transform_off_and_deletes_it(string list, char letter)
    {
        using Panel_ panel = await Panel_.OpenAsync(() => Listing(list));
        await panel.RestAsync();
        PlacementSection view = panel.View.GetVisualDescendants().OfType<PlacementSection>().Single();
        Transform transform = panel.Transforms.Single(item => Letter(item) == letter);
        var menu = (FAMenuFlyout)view.ContextFlyout!;

        Choose(Strings.Visible);
        Assert.That(transform.IsEnabled.Value, Is.False);
        HeadlessTestHelpers.Click(view.GetVisualDescendants().OfType<ObjectRow>().Single().FindControl<ToggleButton>("visibilityButton")!);
        await panel.RestAsync();
        Assert.That(transform.IsEnabled.Value, Is.True);

        Choose(Strings.Delete);
        Assert.That(panel.Transforms, Does.Not.Contain(transform));
        panel.History.Undo();
        Assert.That(panel.Transforms, Does.Contain(transform));

        // Beside the fields it is the menu of all transforms together.
        await panel.RestAsync();
        HeadlessTestHelpers.Click(view.FindControl<Button>("flipHorizontallyButton")!, move: true, button: MouseButton.Right);
        HeadlessTestHelpers.Render(3);
        Assert.That((menu.IsOpen, Find(Strings.Visible).IsVisible, Find(Strings.Delete).IsVisible), Is.EqualTo((true, false, false)));

        void Choose(string text)
        {
            IProperty first = transform.GetDisplayProperties().First();
            panel.Window.MouseMove(HeadlessTestHelpers.Center(panel.Field(first), panel.Window));
            HeadlessTestHelpers.Render(2);
            var grip = view.GetVisualDescendants().OfType<Avalonia.Controls.Border>().Single(border => border.Name == "transformGrip");
            HeadlessTestHelpers.Click(grip, move: true, button: MouseButton.Right);
            HeadlessTestHelpers.Render(3);
            Assert.That((menu.IsOpen, Find(text).IsVisible), Is.EqualTo((true, true)));
            HeadlessTestHelpers.Click(Find(text), move: true, ticks: 3);
            HeadlessTestHelpers.Render(3);
        }

        FAMenuFlyoutItem Find(string text) => menu.Items.OfType<FAMenuFlyoutItem>().First(item => item.Text == text);
    }

    [AvaloniaTest]
    public async Task A_transform_that_takes_the_place_of_another_keeps_its_row()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => Listing("TRST"));
        var replacement = new TranslateTransform(7, 0);
        panel.Transforms[3] = replacement;
        HeadlessTestHelpers.Render(3);

        ObjectRow row = panel.View.GetVisualDescendants().OfType<PlacementSection>().Single().GetVisualDescendants().OfType<ObjectRow>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(row.IsEffectivelyVisible, Is.True);
            Assert.That(((TransformEditorViewModel)row.DataContext!).Value.Value, Is.SameAs(replacement));
            Assert.That(panel.Placement.Units[^1].Transform, Is.SameAs(replacement));
        });
    }

    // What a reference gives belongs to another element, and is locked with that one.
    [AvaloniaTest]
    public async Task Transforms_of_a_locked_element_keep_their_order_where_they_are_followed()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        RectShape owner = Listing("TRSKT");
        await TestShell.AddElementAsync(panel.EditorContext, () => owner, MediaTime.Zero, MediaTime.FromSeconds(2), 1);
        Element other = panel.EditorContext.Scene.Children.Single(element => element.Objects.Contains(owner));
        var followed = (TransformGroup)owner.Transform.Value!;
        ((RectShape)panel.Object).Transform.Expression = new ReferenceExpression<Transform?>(followed.Id.Value);
        HeadlessTestHelpers.Render(4);
        PlacementSectionViewModel placement = panel.Placement;
        Transform[] before = [.. followed.Children];
        Assert.That(placement.CanReorder, Is.True);

        other.IsLocked.Value = true;
        placement.Move(before[3], 0);
        placement.Delete(before[3]);
        placement.Delete(placement.Items.OfType<ListItemEditorViewModel<Transform>>().Single());
        Assert.That((placement.CanEditTransforms, followed.Children.SequenceEqual(before)), Is.EqualTo((false, true)));

        other.IsLocked.Value = false;
        placement.Move(before[3], 0);
        Assert.That(followed.Children[0], Is.SameAs(before[3]));
    }

    // As the position, the rotation and the scale of a 3D object.
    [AvaloniaTest]
    public async Task A_rotation_in_space_is_a_table()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => Listing("TRSD"));
        await panel.RestAsync();
        var rotation = panel.Transforms.OfType<Rotation3DTransform>().Single();
        Vector3Editor<float>[] rows = [.. panel.View.GetVisualDescendants().OfType<Vector3Editor<float>>()];
        Assert.Multiple(() =>
        {
            Assert.That(rows.Select(row => row.Header), Is.EqualTo(new[] { $"{GraphicsStrings.Rotation3DTransform} (°)", GraphicsStrings.Center }));
            Assert.That(rows.Select(row => row.EditorStyle), Is.All.EqualTo(PropertyEditorStyle.Field));
            Assert.That(panel.Editor(rotation.RotationZ), Is.SameAs(rows[0].DataContext));
        });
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

    // One transform for each letter. A small one is off.
    private static RectShape Listing(string letters)
    {
        var group = new TransformGroup();
        foreach (char letter in letters)
        {
            Transform transform = char.ToUpperInvariant(letter) switch
            {
                'T' => new TranslateTransform(),
                'R' => new RotationTransform(),
                'S' => new ScaleTransform(),
                'K' => new SkewTransform(),
                'D' => new Rotation3DTransform(),
                _ => new TransformGroup(),
            };
            transform.IsEnabled.Value = char.IsUpper(letter);
            group.Children.Add(transform);
        }

        return new RectShape { Transform = { Value = group } };
    }

    private static char Letter(Transform transform) => transform switch
    {
        TranslateTransform => 'T',
        RotationTransform => 'R',
        ScaleTransform => 'S',
        SkewTransform => 'K',
        Rotation3DTransform => 'D',
        _ => 'G',
    };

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
