using System.ComponentModel.DataAnnotations;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Beutl.Animation.Easings;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Engine;
using Beutl.Language;
using Beutl.PropertyAdapters;
using Beutl.Services;
using Beutl.Testing.Headless;
using static Beutl.HeadlessUITests.EasingListHelper;
using static Beutl.HeadlessUITests.PropertyEditorTestHost;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class EasingEditorTests
{
    // EasingCurveEditor insets its plot so handles on the corners stay inside the bounds.
    private const double PlotInset = 12;

    [AvaloniaTest]
    [TestCase(EditorSurface.Property)]
    [TestCase(EditorSurface.Node)]
    [TestCase(EditorSurface.Settings)]
    [TestCase(EditorSurface.ListItem)]
    public void Easing_property_uses_the_easing_editor_in_every_context(EditorSurface surface)
    {
        var holder = new EasingHolder();
        var (vm, control) = CreateControl(new EnginePropertyAdapter<Easing>(holder.Curve, holder), surface);
        using var _ = vm;

        Assert.That(vm, Is.TypeOf<EasingEditorViewModel<Easing>>());
        Assert.That(vm.GetService(typeof(LibraryService)), Is.SameAs(TestShell.Library));
        Assert.That(control, Is.TypeOf<EasingEditor>());
        var editor = (EasingEditor)control;
        Assert.Multiple(() =>
        {
            Assert.That(editor.Value, Is.SameAs(holder.Curve.Value));
            Assert.That(editor.Items!.Select(item => item.Type),
                Does.Contain(typeof(LinearEasing)).And.Contain(typeof(SplineEasing)).And.Contain(typeof(BounceEaseInOut)));
        });
    }

    [AvaloniaTest]
    public void Derived_easing_property_offers_only_assignable_easings()
    {
        var holder = new EasingHolder();
        var (vm, control) = CreateControl(new EnginePropertyAdapter<SplineEasing>(holder.Spline, holder));
        using var _ = vm;

        Assert.That(vm, Is.TypeOf<EasingEditorViewModel<SplineEasing>>());
        Assert.That(((EasingEditor)control).Items!.Select(item => item.Type), Is.EqualTo(new[] { typeof(SplineEasing) }));
    }

    [Test]
    public void Registered_easings_follow_the_built_in_ones_with_their_display_names()
    {
        EasingItem[] items = EasingItems.CreateEditorItems(
            typeof(Easing),
            [typeof(DisplayedEasing), typeof(AbstractEasing), typeof(ParameterizedEasing), typeof(ThrowingEasing), typeof(LinearEasing)],
            _ => null);
        EasingItem[] splines = EasingItems.CreateEditorItems(
            typeof(SplineEasing), [typeof(DisplayedEasing), typeof(DerivedSpline)], _ => null);

        Assert.Multiple(() =>
        {
            Assert.That(items[^1].Type, Is.EqualTo(typeof(DisplayedEasing)));
            Assert.That(items[^1].DisplayName, Is.EqualTo("Custom wave"));
            Assert.That(items[^1].Description, Is.EqualTo("A registered test easing"));
            Assert.That(items.Count(item => item.Type == typeof(LinearEasing)), Is.EqualTo(1));
            Assert.That(items.Select(item => item.Type),
                Has.None.EqualTo(typeof(AbstractEasing))
                    .And.None.EqualTo(typeof(ParameterizedEasing))
                    .And.None.EqualTo(typeof(ThrowingEasing)));
            Assert.That(splines.Select(item => item.Type), Is.EqualTo(new[] { typeof(SplineEasing), typeof(DerivedSpline) }));
        });
    }

    [Test]
    public void Configured_easing_presets_each_get_a_choice_beside_the_type_based_fallback()
    {
        using var library = new LibraryService();
        const string firstId = "Beutl.HeadlessUITests.Easing.First";
        const string secondId = "Beutl.HeadlessUITests.Easing.Second";
        var first = new SingleTypeLibraryItem(
            KnownLibraryItemFormats.Easing,
            typeof(SplineEasing),
            "First spline preset",
            null,
            firstId,
            () => new SplineEasing(0.2f, 0f, 0.4f, 1f));
        var second = new SingleTypeLibraryItem(
            KnownLibraryItemFormats.Easing,
            typeof(SplineEasing),
            "Second spline preset",
            null,
            secondId,
            () => new SplineEasing(0.8f, 0f, 0.9f, 1f));
        using var registration = library.RegisterItems([first, second]);

        EasingItem[] items = EasingItems.CreateEditorItems(typeof(Easing), library);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(items.Count(item => item.DisplayName == "First spline preset"), Is.EqualTo(1));
            Assert.That(items.Count(item => item.DisplayName == "Second spline preset"), Is.EqualTo(1));
            Assert.That(items.Count(item => item.Type == typeof(SplineEasing)
                                             && item.DisplayName is not ("First spline preset" or "Second spline preset")),
                Is.EqualTo(1), "The built-in SplineEasing type choice stays once beside the configured presets.");
        }
    }

    [Test]
    public void Library_registered_names_take_precedence_over_display_attributes()
    {
        var registration = new SingleTypeLibraryItem(
            KnownLibraryItemFormats.Easing, typeof(DisplayedEasing), "Library wave", "Registered description");
        EasingItem item = EasingItems.CreateEditorItems(
                typeof(Easing), [typeof(DisplayedEasing)], type => type == typeof(DisplayedEasing) ? registration : null)
            .Single(item => item.Type == typeof(DisplayedEasing));

        Assert.Multiple(() =>
        {
            Assert.That(item.DisplayName, Is.EqualTo("Library wave"));
            Assert.That(item.Description, Is.EqualTo("Registered description"));
        });
    }

    [Test]
    public void A_multiple_format_easing_registration_keeps_its_name_and_description()
    {
        using var library = new LibraryService();
        var item = new MultipleTypeLibraryItem("Shared easing", "Registered for several formats")
            .Bind<DisplayedEasing>(KnownLibraryItemFormats.Easing);
        using var registration = library.RegisterItems([item]);

        EasingItem registered = EasingItems.CreateEditorItems(typeof(Easing), library)
            .Single(easing => easing.Type == typeof(DisplayedEasing));

        Assert.Multiple(() =>
        {
            Assert.That(registered.DisplayName, Is.EqualTo("Shared easing"));
            Assert.That(registered.Description, Is.EqualTo("Registered for several formats"));
        });
    }

    [AvaloniaTest]
    public void Switching_between_two_presets_of_the_same_type_updates_the_value()
    {
        var firstRegistration = new SingleTypeLibraryItem(
            KnownLibraryItemFormats.Easing,
            typeof(SplineEasing),
            "First configured spline",
            null,
            "Beutl.Tests.Switch.First",
            () => new SplineEasing(0.1f, 0f, 0.2f, 1f));
        var secondRegistration = new SingleTypeLibraryItem(
            KnownLibraryItemFormats.Easing,
            typeof(SplineEasing),
            "Second configured spline",
            null,
            "Beutl.Tests.Switch.Second",
            () => new SplineEasing(0.8f, 0f, 0.9f, 1f));
        using var registration = TestShell.Library.RegisterItems([firstRegistration, secondRegistration]);
        var holder = new EasingHolder();
        holder.Curve.Value = new SplineEasing(0.5f, 0.1f, 0.7f, 0.9f);
        using var scope = new CurveEditorScope(holder, holder.Curve, height: 320);
        Window window = scope.Window;
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            EasingPicker picker = Open(scope.Editor);
            EasingItem first = scope.Editor.Items!.Single(item => item.DisplayName == "First configured spline");
            EasingItem second = scope.Editor.Items!.Single(item => item.DisplayName == "Second configured spline");

            Click(Kinds(picker).Single(kind => kind.Tag == first));
            HeadlessTestHelpers.Render();
            Easing? firstValue = holder.Curve.Value;
            Click(Kinds(picker).Single(kind => kind.Tag == second));
            HeadlessTestHelpers.Render();

            Assert.Multiple(() =>
            {
                Assert.That(firstValue, Is.TypeOf<SplineEasing>());
                Assert.That(holder.Curve.Value, Is.Not.SameAs(firstValue));
                Assert.That(ChosenKind(picker), Is.EqualTo(second.DisplayName));
            });
        }
        finally
        {
            window.Close();
        }
    }

    // Only the values of an easing are stored, and not which preset it was chosen as.
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void A_preset_is_marked_when_the_list_opens_again_also_after_the_project_does(bool opensProjectAgain)
    {
        using var registration = TestShell.Library.RegisterItems(
        [
            Preset("Soft", () => new SplineEasing(0.1f, 0f, 0.2f, 1f)),
            Preset("Hard", () => new SplineEasing(0.8f, 0f, 0.9f, 1f)),
            // The curve that the list draws for splines in general.
            Preset("Drawn", () => new SplineEasing(0.75f, 0.1f, 0.25f, 0.9f)),
            // This type cannot be made without values, so the list has nothing but its presets.
            Preset("Half", () => new ScaledEasing(0.5f)),
            Preset("Double", () => new ScaledEasing(2f)),
            // Without values, this one equals what its type offers, which is not the preset.
            Preset("My cubic", () => new CubicEaseOut()),
        ]);
        var holder = new EasingHolder();
        var scope = new CurveEditorScope(holder, holder.Curve, height: 320);
        try
        {
            EasingPicker picker = Show();
            foreach (string name in new[] { "Hard", "Drawn", "Double", "Half", "Soft" })
            {
                ChooseKind(picker, name);
                picker = OpenAgain();
                Assert.That((ChosenKind(picker), scope.Editor.ShownItem!.DisplayName), Is.EqualTo((name, name)));
            }

            // The handles stay where the preset had them.
            ChooseKind(picker, GraphicsStrings.SplineEasing);
            picker = OpenAgain();
            Assert.That(ChosenKind(picker), Is.EqualTo(opensProjectAgain ? "Soft" : GraphicsStrings.SplineEasing));

            holder.Curve.Value = new CubicEaseOut();
            picker = OpenAgain();
            Assert.That(ChosenKind(picker), Is.EqualTo(GraphicsStrings.CubicEaseOut));

            // One that no preset has made, as an edit by another program.
            holder.Curve.Value = new ScaledEasing(3f);
            picker = OpenAgain();
            Assert.That(ChosenKind(picker), Is.Null);
        }
        finally
        {
            scope.Window.Close();
            scope.Dispose();
        }

        EasingPicker Show()
        {
            scope.Window.Show();
            HeadlessTestHelpers.Render(3);
            return Open(scope.Editor);
        }

        EasingPicker OpenAgain()
        {
            EasingListHelper.Close(scope.Editor);
            if (!opensProjectAgain) return Open(scope.Editor);

            scope.Window.Close();
            scope.Dispose();
            holder = new EasingHolder { Curve = { Value = holder.Curve.Value.Copy() } };
            scope = new CurveEditorScope(holder, holder.Curve, height: 320);
            return Show();
        }

        static void ChooseKind(EasingPicker picker, string name)
        {
            Click(Kinds(picker).Single(kind => ((EasingItem)kind.Tag!).DisplayName == name));
            HeadlessTestHelpers.Render();
        }

        static SingleTypeLibraryItem Preset<T>(string name, Func<T> create) where T : Easing
            => new(KnownLibraryItemFormats.Easing, typeof(T), name, null, $"Beutl.Tests.Again.{name}", () => create());
    }

    [AvaloniaTest]
    public void The_preset_list_shows_the_readable_localized_name()
    {
        var holder = new EasingHolder();
        holder.Curve.Value = new CircularEaseInOut();
        using var scope = new CurveEditorScope(holder, holder.Curve, height: 320);
        Window window = scope.Window;
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            EasingItem circular = scope.Editor.Items!.Single(item => item.Type == typeof(CircularEaseInOut));
            Assert.Multiple(() =>
            {
                Assert.That(circular.DisplayName, Is.EqualTo(GraphicsStrings.CircularEaseInOut));
                Assert.That(circular.DisplayName, Is.Not.EqualTo(nameof(CircularEaseInOut)));
                Assert.That(circular.DisplayName, Does.Contain("·"));
                Assert.That(PickerButton(scope.Editor).GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text),
                    Does.Contain(circular.DisplayName));
            });

            EasingPicker picker = Open(scope.Editor);
            Assert.Multiple(() =>
            {
                Assert.That(ChosenKind(picker), Is.EqualTo(circular.DisplayName));
                Assert.That(picker.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text),
                    Does.Contain(EasingFamilies.GetFamily(circular.DisplayName)).And.Not.Contain(nameof(CircularEaseInOut)));
            });
            HeadlessCapture.SaveIfRequested(window, nameof(EasingEditorTests), "localized-preset-names");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void Choosing_an_easing_writes_a_new_instance_as_one_history_entry()
    {
        var holder = new EasingHolder();
        Easing original = holder.Curve.Value;
        using var scope = new CurveEditorScope(holder, holder.Curve, height: 320);
        EasingEditor editor = scope.Editor;
        Window window = scope.Window;
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            EasingPicker picker = Open(editor);
            Assert.That(editor.ShownItem!.Type, Is.EqualTo(typeof(LinearEasing)));
            EasingItem cubic = editor.Items!.Single(item => item.Type == typeof(CubicEaseOut));

            ChooseWay(picker, EasingWay.Out);

            Assert.Multiple(() =>
            {
                Assert.That(holder.Curve.Value, Is.TypeOf<CubicEaseOut>());
                Assert.That(holder.Curve.Value, Is.Not.SameAs(cubic.Preview),
                    "The item preview must not be shared with the property.");
                Assert.That(scope.History.UndoCount, Is.EqualTo(1));
            });

            Assert.That(scope.History.Undo(), Is.True);
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(holder.Curve.Value, Is.SameAs(original));
                Assert.That(editor.ShownItem!.Type, Is.EqualTo(typeof(LinearEasing)));
                Assert.That(Ways(picker).SelectedIndex, Is.Zero);
                Assert.That(scope.History.UndoCount, Is.EqualTo(0), "Following an undo must not record an edit.");
                Assert.That(scope.History.RedoCount, Is.EqualTo(1));
            });

            Assert.That(scope.History.Redo(), Is.True);
            HeadlessTestHelpers.Settle();
            Assert.That(editor.ShownItem!.Type, Is.EqualTo(typeof(CubicEaseOut)));
            Assert.That(ChosenKind(picker), Is.EqualTo(cubic.DisplayName));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void Dragging_a_spline_control_point_replaces_the_spline_as_one_history_entry()
    {
        var holder = new EasingHolder();
        var original = new SplineEasing(0.25f, 0.1f, 0.25f, 1f);
        holder.Curve.Value = original;
        using var scope = new CurveEditorScope(holder, holder.Curve, height: 400);
        EasingEditor editor = scope.Editor;
        Window window = scope.Window;
        try
        {
            window.Show();
            EasingCurveEditor curve = editor.GetVisualDescendants().OfType<EasingCurveEditor>().Single();
            Point start = ToWindow(window, curve, 0.25, 0.1);
            TimelineTestHost.WaitForHitTest(window, curve, start);

            window.MouseMove(start);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(ToWindow(window, curve, 0.4, 0.3));

            var dragging = (SplineEasing)holder.Curve.Value;
            Assert.Multiple(() =>
            {
                Assert.That(dragging, Is.Not.SameAs(original));
                Assert.That(dragging.X1, Is.EqualTo(0.4).Within(0.01));
                Assert.That(dragging.Y1, Is.EqualTo(0.3).Within(0.01));
                Assert.That(curve.Easing, Is.SameAs(dragging));
                Assert.That(original.X1, Is.EqualTo(0.25f), "The displayed spline must not be mutated.");
            });

            Point end = ToWindow(window, curve, 0.5, 0.6);
            window.MouseMove(end);
            window.MouseUp(end, MouseButton.Left);
            HeadlessTestHelpers.Settle();

            var edited = (SplineEasing)holder.Curve.Value;
            Assert.Multiple(() =>
            {
                Assert.That(edited.X1, Is.EqualTo(0.5).Within(0.01));
                Assert.That(edited.Y1, Is.EqualTo(0.6).Within(0.01));
                Assert.That(edited.X2, Is.EqualTo(0.25f));
                Assert.That(edited.Y2, Is.EqualTo(1f));
                Assert.That(scope.History.UndoCount, Is.EqualTo(1));
            });

            Assert.That(scope.History.Undo(), Is.True);
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(holder.Curve.Value, Is.SameAs(original));
                Assert.That(curve.Easing, Is.SameAs(original));
                Assert.That(original.X1, Is.EqualTo(0.25f));
            });
            Assert.That(scope.History.Redo(), Is.True);
            Assert.That(holder.Curve.Value, Is.SameAs(edited));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void Spring_panel_appears_only_for_a_spring()
    {
        var holder = new EasingHolder();
        holder.Curve.Value = new SplineEasing(0.25f, 0.1f, 0.25f, 1f);
        using var scope = new CurveEditorScope(holder, holder.Curve, height: 400);
        EasingEditor editor = scope.Editor;
        Window window = scope.Window;
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(2);
            Panel panel = editor.GetVisualDescendants().OfType<Panel>()
                .Single(candidate => candidate.Name == "PART_SpringPanel");
            Assert.That(panel.IsVisible, Is.False, "A spline has no spring parameters to show.");

            holder.Curve.Value = new SpringEasing(1f, 100f, 10f, 0f);
            HeadlessTestHelpers.Settle();
            NumberEditor<float> massEditor = editor.GetVisualDescendants().OfType<NumberEditor<float>>()
                .Single(candidate => candidate.Name == "PART_SpringMassEditor");
            NumberEditor<float> stiffnessEditor = editor.GetVisualDescendants().OfType<NumberEditor<float>>()
                .Single(candidate => candidate.Name == "PART_SpringStiffnessEditor");
            Assert.Multiple(() =>
            {
                Assert.That(panel.IsVisible, Is.True);
                Assert.That(massEditor.Value, Is.EqualTo(1f));
                Assert.That(stiffnessEditor.Value, Is.EqualTo(100f));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void Spring_parameters_are_editable_from_the_easing_editor_and_undo_as_one_entry([Values] bool isField)
    {
        var holder = new EasingHolder();
        var original = new SpringEasing(1f, 100f, 10f, 0f);
        holder.Curve.Value = original;
        using var scope = new CurveEditorScope(holder, holder.Curve, height: 400);
        EasingEditor editor = scope.Editor;
        if (isField) editor.EditorStyle = PropertyEditorStyle.Field;
        Window window = scope.Window;
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(2);
            Panel panel = editor.GetVisualDescendants().OfType<Panel>()
                .Single(candidate => candidate.Name == "PART_SpringPanel");
            NumberEditor<float> massEditor = editor.GetVisualDescendants().OfType<NumberEditor<float>>()
                .Single(candidate => candidate.Name == "PART_SpringMassEditor");
            NumberEditor<float> stiffnessEditor = editor.GetVisualDescendants().OfType<NumberEditor<float>>()
                .Single(candidate => candidate.Name == "PART_SpringStiffnessEditor");
            Assert.Multiple(() =>
            {
                Assert.That(panel.IsVisible, Is.True);
                Assert.That(massEditor.Value, Is.EqualTo(1f));
                Assert.That(stiffnessEditor.Value, Is.EqualTo(100f));
            });
            HeadlessCapture.SaveIfRequested(window, nameof(EasingEditorTests), "spring-parameters");

            // An out-of-range edit (a mass of 0) is not written and leaves no history.
            massEditor.Value = 0f;
            massEditor.RaiseEvent(new PropertyEditorValueChangedEventArgs<float>(0f, 1f, PropertyEditor.ValueChangedEvent));
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(holder.Curve.Value, Is.SameAs(original));
                Assert.That(massEditor.Value, Is.EqualTo(1f));
                Assert.That(scope.History.UndoCount, Is.Zero);
            });

            massEditor.RaiseEvent(new PropertyEditorValueChangedEventArgs<float>(2f, 1f, PropertyEditor.ValueChangedEvent));
            var preview = (SpringEasing)holder.Curve.Value!;
            Assert.Multiple(() =>
            {
                Assert.That(preview, Is.Not.SameAs(original));
                Assert.That(preview.Mass, Is.EqualTo(2f));
                Assert.That(original.Mass, Is.EqualTo(1f), "The displayed spring must not be mutated.");
                Assert.That(editor.GetVisualDescendants().OfType<EasingCurveEditor>().Single().Easing, Is.SameAs(preview));
            });

            stiffnessEditor.RaiseEvent(new PropertyEditorValueChangedEventArgs<float>(250f, 100f, PropertyEditor.ValueChangedEvent));
            var edited = (SpringEasing)holder.Curve.Value!;
            massEditor.RaiseEvent(new PropertyEditorValueChangedEventArgs<float>(2f, 1f, PropertyEditor.ValueConfirmedEvent));
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(edited.Mass, Is.EqualTo(2f));
                Assert.That(edited.Stiffness, Is.EqualTo(250f));
                Assert.That(scope.History.UndoCount, Is.EqualTo(1));
            });

            Assert.That(scope.History.Undo(), Is.True);
            HeadlessTestHelpers.Settle();
            Assert.That(holder.Curve.Value, Is.SameAs(original));
            Assert.That(scope.History.Redo(), Is.True);
            Assert.That(holder.Curve.Value, Is.SameAs(edited));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void Returning_a_spring_parameter_to_its_start_value_discards_the_preview()
    {
        var holder = new EasingHolder();
        var original = new SpringEasing(1f, 100f, 10f, 0f);
        holder.Curve.Value = original;
        using var scope = new CurveEditorScope(holder, holder.Curve, height: 400);
        EasingEditor editor = scope.Editor;
        Window window = scope.Window;
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(2);
            NumberEditor<float> massEditor = editor.GetVisualDescendants().OfType<NumberEditor<float>>()
                .Single(candidate => candidate.Name == "PART_SpringMassEditor");
            NumberEditor<float> stiffnessEditor = editor.GetVisualDescendants().OfType<NumberEditor<float>>()
                .Single(candidate => candidate.Name == "PART_SpringStiffnessEditor");
            TextBox massBox = massEditor.GetVisualDescendants().OfType<TextBox>().Single();
            TextBox stiffnessBox = stiffnessEditor.GetVisualDescendants().OfType<TextBox>().Single();

            massBox.Focus();
            massBox.SelectAll();
            window.KeyTextInput("2");
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(editor.Value, Is.Not.SameAs(original));
                Assert.That(((SpringEasing)editor.Value!).Mass, Is.EqualTo(2f));
            });

            massBox.SelectAll();
            window.KeyTextInput("1");
            HeadlessTestHelpers.Settle();
            stiffnessBox.Focus();
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(holder.Curve.Value, Is.SameAs(original));
                Assert.That(editor.Value, Is.SameAs(original));
                Assert.That(massEditor.Value, Is.EqualTo(1f));
                Assert.That(scope.History.UndoCount, Is.Zero);
                Assert.That(scope.History.RedoCount, Is.Zero);
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void Returning_a_spring_parameter_to_its_start_value_by_scrubbing_discards_the_preview()
    {
        using var pointerLock = PointerLockScope.Off(TestShell.Configuration.EditorConfig);
        var holder = new EasingHolder();
        var original = new SpringEasing(1f, 100f, 10f, 0f);
        holder.Curve.Value = original;
        using var scope = new CurveEditorScope(holder, holder.Curve, height: 400);
        EasingEditor editor = scope.Editor;
        Window window = scope.Window;
        Beutl.Controls.ControlConfiguration.SetConfiguration(window, TestShell.Configuration);
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(2);
            NumberEditor<float> stiffnessEditor = editor.GetVisualDescendants().OfType<NumberEditor<float>>()
                .Single(candidate => candidate.Name == "PART_SpringStiffnessEditor");
            TextBlock header = stiffnessEditor.GetVisualDescendants().OfType<TextBlock>()
                .Single(candidate => candidate.Name == "PART_HeaderTextBlock");
            Point start = HeadlessTestHelpers.Center(header, window);
            TimelineTestHost.WaitForHitTest(window, header, start);

            window.MouseMove(start);
            window.MouseDown(start, MouseButton.Left);
            HeadlessTestHelpers.Settle();
            window.MouseMove(start + new Vector(6, 0), RawInputModifiers.LeftMouseButton);
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(editor.Value, Is.Not.SameAs(original));
                Assert.That(((SpringEasing)editor.Value!).Stiffness, Is.GreaterThan(100f));
            });

            window.MouseMove(start, RawInputModifiers.LeftMouseButton);
            HeadlessTestHelpers.Settle();
            window.MouseUp(start, MouseButton.Left);
            HeadlessTestHelpers.Render();

            Assert.Multiple(() =>
            {
                Assert.That(holder.Curve.Value, Is.SameAs(original));
                Assert.That(editor.Value, Is.SameAs(original));
                Assert.That(stiffnessEditor.Value, Is.EqualTo(100f));
                Assert.That(scope.History.UndoCount, Is.Zero);
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void Editing_a_replacement_spring_commits_after_an_abandoned_invalid_preview()
    {
        var holder = new EasingHolder();
        var original = new SpringEasing(5f, 100f, 10f, 0f);
        holder.Curve.Value = original;
        using var scope = new CurveEditorScope(holder, holder.Curve, height: 400);
        EasingEditor editor = scope.Editor;
        Window window = scope.Window;
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(2);
            NumberEditor<float> massEditor = editor.GetVisualDescendants().OfType<NumberEditor<float>>()
                .Single(candidate => candidate.Name == "PART_SpringMassEditor");
            NumberEditor<float> stiffnessEditor = editor.GetVisualDescendants().OfType<NumberEditor<float>>()
                .Single(candidate => candidate.Name == "PART_SpringStiffnessEditor");
            TextBox massBox = massEditor.GetVisualDescendants().OfType<TextBox>().Single();
            TextBox stiffnessBox = stiffnessEditor.GetVisualDescendants().OfType<TextBox>().Single();

            massBox.Focus();
            massBox.SelectAll();
            window.KeyTextInput("6");
            HeadlessTestHelpers.Settle();
            Assert.That(((SpringEasing)editor.Value!).Mass, Is.EqualTo(6f));

            massBox.SelectAll();
            window.KeyTextInput("x");
            HeadlessTestHelpers.Settle();
            // The invalid text leaves the preview pending without a confirmation.
            PickerButton(editor).Focus();
            HeadlessTestHelpers.Settle();

            EasingPicker picker = Open(editor);
            ChooseKind(picker, typeof(LinearEasing));
            ChooseKind(picker, typeof(SpringEasing));
            Close(editor);
            Assert.Multiple(() =>
            {
                Assert.That(holder.Curve.Value, Is.TypeOf<SpringEasing>());
                Assert.That(((SpringEasing)holder.Curve.Value!).Mass, Is.EqualTo(1f));
                Assert.That(massEditor.Value, Is.EqualTo(1f));
            });

            int undoBeforeEdit = scope.History.UndoCount;
            massBox.Focus();
            massBox.SelectAll();
            window.KeyTextInput("5");
            HeadlessTestHelpers.Settle();
            stiffnessBox.Focus();
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(holder.Curve.Value, Is.TypeOf<SpringEasing>());
                Assert.That(((SpringEasing)holder.Curve.Value!).Mass, Is.EqualTo(5f));
                Assert.That(scope.History.UndoCount, Is.EqualTo(undoBeforeEdit + 1));
            });
        }
        finally
        {
            window.Close();
        }
    }

    // The spring rows are ordinary NumberEditors, so they carry their own inset and height: the panel
    // around them cancels their default horizontal margin and adds no spacing of its own, so the rows
    // line up with the curve and stack exactly as property editors do in the inspector.
    [AvaloniaTest]
    public void Spring_parameter_rows_align_with_the_curve_without_extra_spacing()
    {
        var holder = new EasingHolder();
        holder.Curve.Value = new SpringEasing(1f, 100f, 10f, 0f);
        using var scope = new CurveEditorScope(holder, holder.Curve, height: 400);
        EasingEditor editor = scope.Editor;
        Window window = scope.Window;
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(2);
            var panel = editor.GetVisualDescendants().OfType<StackPanel>()
                .Single(candidate => candidate.Name == "PART_SpringPanel");
            NumberEditor<float>[] springEditors = editor.GetVisualDescendants().OfType<NumberEditor<float>>()
                .Where(candidate => candidate.Name?.StartsWith("PART_Spring", StringComparison.Ordinal) == true)
                .ToArray();
            EasingCurveEditor curve = editor.GetVisualDescendants().OfType<EasingCurveEditor>().Single();
            NumberEditor<float> massEditor = springEditors.Single(x => x.Name == "PART_SpringMassEditor");
            TextBlock massHeader = massEditor.GetVisualDescendants().OfType<TextBlock>()
                .Single(text => text.Text == GraphicsStrings.SpringEasing_Mass);

            Assert.Multiple(() =>
            {
                Assert.That(panel.Margin, Is.EqualTo(new Thickness(-4, 0, -4, 0)));
                Assert.That(panel.Spacing, Is.Zero);
                Assert.That(springEditors, Has.Length.EqualTo(4));
                Assert.That(springEditors.Select(x => x.Margin),
                    Is.All.EqualTo(new Thickness(4, 0, 4, 0)),
                    "Each spring row keeps the standard PropertyEditor margin the panel cancels.");
                double Left(Control control) => control.TranslatePoint(default, window)!.Value.X;
                Assert.That(Left(massHeader), Is.EqualTo(Left(curve)).Within(0.5),
                    "The first spring header starts where the curve starts.");
                for (int i = 1; i < springEditors.Length; i++)
                {
                    Assert.That(springEditors[i].Bounds.Y - springEditors[i - 1].Bounds.Y,
                        Is.EqualTo(springEditors[i - 1].Bounds.Height).Within(0.5),
                        "Rows stack back to back, as property editors do.");
                }
            });
            HeadlessCapture.SaveIfRequested(window, nameof(EasingEditorTests), "spring-parameters");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void Rejected_drag_steps_keep_showing_the_property_value()
    {
        var holder = new EasingHolder();
        Easing original = holder.Bounded.Value;
        using var scope = new CurveEditorScope(holder, holder.Bounded, height: 400);
        EasingEditor editor = scope.Editor;
        Window window = scope.Window;
        try
        {
            window.Show();
            EasingCurveEditor curve = editor.GetVisualDescendants().OfType<EasingCurveEditor>().Single();
            Point start = ToWindow(window, curve, 0.25, 0.1);
            TimelineTestHost.WaitForHitTest(window, curve, start);

            window.MouseMove(start);
            window.MouseDown(start, MouseButton.Left);
            // The validator rejects overshoot, so the property keeps its value and raises no change.
            window.MouseMove(ToWindow(window, curve, 0.25, 1.4));
            Assert.Multiple(() =>
            {
                Assert.That(holder.Bounded.Value, Is.SameAs(original));
                Assert.That(editor.Value, Is.SameAs(original));
                Assert.That(curve.Easing, Is.SameAs(original));
            });

            Point end = ToWindow(window, curve, 0.4, 0.6);
            window.MouseMove(end);
            window.MouseUp(end, MouseButton.Left);
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(((SplineEasing)holder.Bounded.Value).Y1, Is.EqualTo(0.6).Within(0.01));
                Assert.That(curve.Easing, Is.SameAs(holder.Bounded.Value));
                Assert.That(scope.History.UndoCount, Is.EqualTo(1));
            });
        }
        finally
        {
            window.Close();
        }
    }

    // The handle cannot be let go of in a place where it is out of reach.
    [AvaloniaTest]
    [TestCase(1.9)]
    [TestCase(-0.9)]
    public void A_handle_stays_in_sight_while_it_is_dragged_out_of_the_plot(double y)
    {
        var curve = new EasingCurveEditor
        {
            Easing = new SplineEasing(0.25f, 0.1f, 0.25f, 1f),
            Background = Brushes.Black,
            GridBrush = Brushes.Black,
            CurveBrush = Brushes.Black,
            HandleBrush = Brushes.Magenta,
        };
        curve.Editing += (_, e) => curve.Easing = e.NewValue;
        var window = new Window { Content = curve, Width = 300, Height = 200 };
        try
        {
            window.Show();
            Point start = ToWindow(window, curve, 0.25, 0.1);
            TimelineTestHost.WaitForHitTest(window, curve, start);
            HeadlessTestHelpers.Render(2);
            int pixels = HandlePixels(window);

            window.MouseMove(start);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(ToWindow(window, curve, 0.6, y));
            HeadlessTestHelpers.Render(2);

            Assert.That(curve.IsDragging, Is.True);
            var dragged = (SplineEasing)curve.Easing!;
            Assert.That((double)dragged.X1, Is.EqualTo(0.6).Within(0.01));
            Assert.That((double)dragged.Y1, Is.EqualTo(y).Within(0.01));
            Assert.That(HandlePixels(window), Is.GreaterThan(pixels * 0.9));
            window.MouseUp(start, MouseButton.Left);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void Curve_editor_reads_the_pointer_by_the_range_that_a_drag_began_with()
    {
        var spline = new SplineEasing(0.25f, 0.1f, 0.25f, 1f);
        var curve = new EasingCurveEditor { Easing = spline };
        var edits = new List<EasingCurveEditedEventArgs>();
        var commits = new List<EasingCurveEditedEventArgs>();
        curve.Editing += (_, e) =>
        {
            edits.Add(e);
            curve.Easing = e.NewValue;
        };
        curve.Edited += (_, e) => commits.Add(e);
        var window = new Window { Content = curve, Width = 300, Height = 200 };
        try
        {
            window.Show();
            Point start = ToWindow(window, curve, 0.25, 0.1);
            TimelineTestHost.WaitForHitTest(window, curve, start);

            window.MouseMove(start);
            window.MouseDown(start, MouseButton.Left);
            // Positions are computed in the [0, 1] range that was shown when the drag began.
            window.MouseMove(ToWindow(window, curve, 0.3, 1.4));
            window.MouseMove(ToWindow(window, curve, 0.3, 1.2));
            Point end = ToWindow(window, curve, 0.3, 1.5);
            window.MouseMove(end);
            window.MouseUp(end, MouseButton.Left);

            var edited = (SplineEasing)curve.Easing!;
            Assert.Multiple(() =>
            {
                Assert.That(edits, Has.Count.EqualTo(3));
                Assert.That(edits[1].NewValue.Y1, Is.EqualTo(1.2).Within(0.01));
                Assert.That(edited.Y1, Is.EqualTo(1.5).Within(0.01));
                Assert.That(commits, Has.Count.EqualTo(1));
                Assert.That(commits[0].OldValue, Is.SameAs(spline));
                Assert.That(commits[0].NewValue, Is.SameAs(edited));
                Assert.That(spline.Y1, Is.EqualTo(0.1f));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void A_drag_back_to_the_press_position_restores_the_original_without_an_edit()
    {
        var spline = new SplineEasing(0.25f, 0.1f, 0.25f, 1f);
        var curve = new EasingCurveEditor { Easing = spline };
        var commits = new List<EasingCurveEditedEventArgs>();
        curve.Editing += (_, e) => curve.Easing = e.NewValue;
        curve.Edited += (_, e) =>
        {
            commits.Add(e);
            curve.Easing = e.NewValue;
        };
        var window = new Window { Content = curve, Width = 300, Height = 200 };
        try
        {
            window.Show();
            // Off-centre on the handle: the press alone must not move the control point.
            Point press = ToWindow(window, curve, 0.25, 0.1) + new Vector(3, -2);
            TimelineTestHost.WaitForHitTest(window, curve, press);

            window.MouseMove(press);
            window.MouseDown(press, MouseButton.Left);
            window.MouseMove(ToWindow(window, curve, 0.6, 0.6));
            Assert.That(curve.Easing, Is.Not.SameAs(spline));
            window.MouseMove(press);
            window.MouseUp(press, MouseButton.Left);

            Assert.Multiple(() =>
            {
                Assert.That(commits, Has.Count.EqualTo(1));
                Assert.That(commits[0].OldValue, Is.SameAs(spline));
                Assert.That(commits[0].NewValue, Is.SameAs(spline), "An unchanged drag reports the original as the result.");
                Assert.That(curve.Easing, Is.SameAs(spline));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void An_unchanged_drag_commits_nothing_and_restores_the_original_instance()
    {
        var holder = new EasingHolder();
        var original = new SplineEasing(0.25f, 0.1f, 0.25f, 1f);
        holder.Curve.Value = original;
        using var scope = new CurveEditorScope(holder, holder.Curve, height: 400);
        EasingEditor editor = scope.Editor;
        Window window = scope.Window;
        try
        {
            window.Show();
            EasingCurveEditor curve = editor.GetVisualDescendants().OfType<EasingCurveEditor>().Single();
            Point press = ToWindow(window, curve, 0.25, 0.1);
            TimelineTestHost.WaitForHitTest(window, curve, press);

            window.MouseMove(press);
            window.MouseDown(press, MouseButton.Left);
            window.MouseMove(ToWindow(window, curve, 0.6, 0.6));
            Assert.That(holder.Curve.Value, Is.Not.SameAs(original));
            window.MouseMove(press);
            window.MouseUp(press, MouseButton.Left);
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(holder.Curve.Value, Is.SameAs(original));
                Assert.That(editor.Value, Is.SameAs(original));
                Assert.That(scope.History.UndoCount, Is.Zero);
                Assert.That(scope.History.HasPendingOperations, Is.False);
            });

            // A commit from another feature, such as the one before an export, must not record the drag.
            scope.History.Commit();
            Assert.That(scope.History.UndoCount, Is.Zero);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void An_unchanged_drag_keeps_another_features_pending_edit()
    {
        var holder = new EasingHolder();
        var original = new SplineEasing(0.25f, 0.1f, 0.25f, 1f);
        holder.Curve.Value = original;
        using var scope = new CurveEditorScope(holder, holder.Curve, height: 400);
        EasingEditor editor = scope.Editor;
        Window window = scope.Window;
        try
        {
            window.Show();
            EasingCurveEditor curve = editor.GetVisualDescendants().OfType<EasingCurveEditor>().Single();
            Point press = ToWindow(window, curve, 0.25, 0.1);
            TimelineTestHost.WaitForHitTest(window, curve, press);
            // Another feature's edit that has not been committed yet, like a timeline nudge.
            Easing previous = holder.Spline.Value;
            holder.Spline.Value = new SplineEasing(0.5f, 0.5f, 0.5f, 0.5f);
            Assert.That(scope.History.HasPendingOperations, Is.True);
            Easing nudged = holder.Spline.Value;

            window.MouseMove(press);
            window.MouseDown(press, MouseButton.Left);
            window.MouseMove(ToWindow(window, curve, 0.6, 0.6));
            window.MouseMove(press);
            window.MouseUp(press, MouseButton.Left);
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(holder.Spline.Value, Is.SameAs(nudged), "The other edit must survive.");
                Assert.That(scope.History.HasPendingOperations, Is.True, "The drag must not commit the other edit early.");
                Assert.That(scope.History.UndoCount, Is.Zero);
                Assert.That(holder.Curve.Value, Is.SameAs(original));
                Assert.That(editor.Value, Is.SameAs(original));
            });

            // The other edit is still in history, not only in the property.
            scope.History.Commit();
            Assert.That(scope.History.Undo(), Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(holder.Spline.Value, Is.SameAs(previous));
                Assert.That(holder.Curve.Value, Is.SameAs(original));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void A_rejected_easing_choice_keeps_showing_the_property_value()
    {
        var holder = new EasingHolder();
        Easing original = holder.Bounded.Value;
        using var scope = new CurveEditorScope(holder, holder.Bounded, height: 320);
        EasingEditor editor = scope.Editor;
        Window window = scope.Window;
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            EasingPicker picker = Open(editor);
            ChooseWay(picker, EasingWay.Out);
            Assert.That(holder.Bounded.Value, Is.InstanceOf<CubicEaseOut>());
            // The property goes back to its default instead.
            ChooseKind(picker, typeof(ElasticEaseOut));

            Assert.Multiple(() =>
            {
                Assert.That(holder.Bounded.Value, Is.SameAs(original));
                Assert.That(editor.Value, Is.SameAs(original));
                Assert.That(picker.Value, Is.SameAs(original));
                Assert.That(ChosenKind(picker), Is.EqualTo(GraphicsStrings.SplineEasing));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void Only_the_pointer_that_began_a_drag_moves_or_ends_it()
    {
        var curve = new EasingCurveEditor { Easing = new SplineEasing(0.25f, 0.1f, 0.25f, 1f) };
        int edits = 0;
        int commits = 0;
        curve.Editing += (_, e) =>
        {
            edits++;
            curve.Easing = e.NewValue;
        };
        curve.Edited += (_, _) => commits++;
        var window = new Window { Content = curve, Width = 300, Height = 200 };
        try
        {
            window.Show();
            Point press = ToWindow(window, curve, 0.25, 0.1);
            TimelineTestHost.WaitForHitTest(window, curve, press);
            window.MouseMove(press);
            window.MouseDown(press, MouseButton.Left);

            var touch = new Pointer(Pointer.GetNextFreeId(), PointerType.Touch, isPrimary: false);
            Point elsewhere = ToWindow(window, curve, 0.8, 0.8);
            curve.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, curve, touch, window, elsewhere,
                0, new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.Other), KeyModifiers.None));
            curve.RaiseEvent(new PointerReleasedEventArgs(curve, touch, window, elsewhere,
                0, new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.Other), KeyModifiers.None, MouseButton.None));
            // A real touch is implicitly captured, so its release also raises a capture loss.
            curve.RaiseEvent(new PointerCaptureLostEventArgs(curve, touch));
            Assert.Multiple(() =>
            {
                Assert.That(edits, Is.Zero);
                Assert.That(commits, Is.Zero);
                Assert.That(curve.IsDragging, Is.True);
            });

            Point end = ToWindow(window, curve, 0.5, 0.5);
            window.MouseMove(end);
            window.MouseUp(end, MouseButton.Left);
            Assert.That((edits, commits), Is.EqualTo((1, 1)));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public void A_non_finite_control_point_leaves_the_other_handle_editable(bool nanFirst)
    {
        var curve = new EasingCurveEditor
        {
            Easing = nanFirst ? new SplineEasing(0.25f, float.NaN, 0.75f, 1f) : new SplineEasing(0.25f, 0.1f, 0.75f, float.NaN)
        };
        int edits = 0;
        curve.Editing += (_, _) => edits++;
        var window = new Window { Content = curve, Width = 300, Height = 200 };
        try
        {
            window.Show();
            // Placed in the [0, 1] range, which the NaN handle must not turn into NaN.
            Point finite = nanFirst ? ToWindow(window, curve, 0.75, 1) : ToWindow(window, curve, 0.25, 0.1);
            TimelineTestHost.WaitForHitTest(window, curve, finite);

            // Far from the drawable handle: the NaN handle must not be grabbed instead.
            Drag(window, ToWindow(window, curve, 0.5, 0.5), ToWindow(window, curve, 0.6, 0.4));
            Assert.That(edits, Is.Zero);

            Drag(window, finite, ToWindow(window, curve, 0.4, 0.8));
            Assert.That(edits, Is.GreaterThan(0));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void An_unchanged_drag_beside_a_non_finite_control_point_reports_the_original()
    {
        var spline = new SplineEasing(0.25f, float.NaN, 0.25f, 1f);
        var curve = new EasingCurveEditor { Easing = spline };
        var commits = new List<EasingCurveEditedEventArgs>();
        curve.Editing += (_, e) => curve.Easing = e.NewValue;
        curve.Edited += (_, e) => commits.Add(e);
        var window = new Window { Content = curve, Width = 300, Height = 200 };
        try
        {
            window.Show();
            Point press = ToWindow(window, curve, 0.25, 1);
            TimelineTestHost.WaitForHitTest(window, curve, press);

            window.MouseMove(press);
            window.MouseDown(press, MouseButton.Left);
            window.MouseMove(ToWindow(window, curve, 0.6, 0.6));
            window.MouseMove(press);
            window.MouseUp(press, MouseButton.Left);

            Assert.That(commits, Has.Count.EqualTo(1));
            Assert.That(commits[0].NewValue, Is.SameAs(spline));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void The_arrow_keys_move_the_selected_control_point_as_one_history_entry_each()
    {
        var holder = new EasingHolder();
        var original = new SplineEasing(0.25f, 0.1f, 0.25f, 1f);
        holder.Curve.Value = original;
        using var scope = new CurveEditorScope(holder, holder.Curve, height: 400);
        Window window = scope.Window;
        try
        {
            window.Show();
            EasingCurveEditor curve = scope.Editor.GetVisualDescendants().OfType<EasingCurveEditor>().Single();
            HeadlessTestHelpers.Render();

            Assert.That(curve.Focus(NavigationMethod.Tab), Is.True);
            Press(window, Key.Right, PhysicalKey.ArrowRight);
            Press(window, Key.Up, PhysicalKey.ArrowUp, RawInputModifiers.Shift);
            HeadlessTestHelpers.Settle();

            var edited = (SplineEasing)holder.Curve.Value;
            Assert.Multiple(() =>
            {
                Assert.That(edited.X1, Is.EqualTo(0.26f).Within(0.0001f));
                Assert.That(edited.Y1, Is.EqualTo(0.2f).Within(0.0001f));
                Assert.That(edited.X2, Is.EqualTo(0.25f));
                Assert.That(edited.Y2, Is.EqualTo(1f));
                Assert.That(original.X1, Is.EqualTo(0.25f), "The displayed spline must not be mutated.");
                Assert.That(scope.History.UndoCount, Is.EqualTo(2));
            });

            Assert.That(scope.History.Undo(), Is.True);
            Assert.That(scope.History.Undo(), Is.True);
            HeadlessTestHelpers.Settle();
            Assert.That(holder.Curve.Value, Is.SameAs(original));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void Tab_reaches_the_second_control_point_and_then_leaves_the_curve()
    {
        var spline = new SplineEasing(0.25f, 0.1f, 0.75f, 0.9f);
        var curve = new EasingCurveEditor { Easing = spline };
        var after = new Button { Content = "after" };
        var window = new Window { Content = new StackPanel { Children = { curve, after } }, Width = 300, Height = 300 };
        var edits = new List<SplineEasing>();
        curve.Edited += (_, e) => edits.Add((SplineEasing)e.NewValue!);
        curve.Editing += (_, e) => curve.Easing = e.NewValue;
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Assert.That(curve.Focus(NavigationMethod.Tab), Is.True);

            Press(window, Key.Tab, PhysicalKey.Tab);
            Assert.That(curve.IsFocused, Is.True);
            HeadlessTestHelpers.Render();
            HeadlessCapture.SaveIfRequested(window, nameof(EasingEditorTests), "keyboard-focus");
            Press(window, Key.Left, PhysicalKey.ArrowLeft);
            Assert.That(edits.Single().X2, Is.EqualTo(0.74f).Within(0.0001f));
            Assert.That(edits.Single().X1, Is.EqualTo(0.25f));

            Press(window, Key.Tab, PhysicalKey.Tab);
            Assert.That(after.IsFocused, Is.True);
        }
        finally
        {
            window.Close();
        }
    }

    // A value column alone leaves too little plot to place a handle with any precision.
    [AvaloniaTest]
    [TestCase(PropertyEditorStyle.Normal)]
    [TestCase(PropertyEditorStyle.Compact)]
    public void The_curve_takes_the_whole_width_of_its_row(PropertyEditorStyle style)
    {
        var holder = new EasingHolder();
        holder.Curve.Value = new SplineEasing(0.25f, 0.1f, 0.25f, 1f);
        using var scope = new CurveEditorScope(holder, holder.Curve, height: 400);
        scope.Editor.EditorStyle = style;
        try
        {
            scope.Window.Show();
            HeadlessTestHelpers.Render();

            EasingCurveEditor curve = scope.Editor.GetVisualDescendants().OfType<EasingCurveEditor>().Single();
            Assert.That(curve.Bounds.Width, Is.GreaterThanOrEqualTo(scope.Editor.Bounds.Width - 8));
        }
        finally
        {
            scope.Window.Close();
        }
    }

    // A wide row's value column has room for the curve, which then lines up with the box that chooses the easing.
    [AvaloniaTest]
    public void The_curve_sits_under_its_box_in_a_wide_row()
    {
        var holder = new EasingHolder();
        holder.Curve.Value = new SplineEasing(0.25f, 0.1f, 0.25f, 1f);
        using var scope = new CurveEditorScope(holder, holder.Curve, height: 400);
        scope.Window.Width = 700;
        try
        {
            scope.Window.Show();
            HeadlessTestHelpers.Render();

            EasingCurveEditor curve = scope.Editor.GetVisualDescendants().OfType<EasingCurveEditor>().Single();
            Button box = PickerButton(scope.Editor);
            double Left(Control control) => control.TranslatePoint(default, scope.Window)!.Value.X;
            Assert.Multiple(() =>
            {
                Assert.That(Left(curve), Is.EqualTo(Left(box)).Within(0.5));
                Assert.That(Left(curve) + curve.Bounds.Width, Is.EqualTo(Left(box) + box.Bounds.Width).Within(0.5));
            });
        }
        finally
        {
            scope.Window.Close();
        }
    }

    // A handle at the end of the range sits on the corner of the plot, where its ring must neither be cut off
    // nor run under the focus border, which takes the outer 3 pixels when the curve is reached with Tab.
    [AvaloniaTest]
    public void The_focus_ring_stays_whole_on_the_corners_of_the_plot()
    {
        var curve = new EasingCurveEditor
        {
            Easing = new SplineEasing(0, -0.5f, 1, 1.5f),
            Background = Brushes.Black,
            GridBrush = Brushes.Black,
            CurveBrush = Brushes.Black,
            HandleBrush = Brushes.White,
            FocusAdorner = null
        };
        var window = new Window { Content = curve, Width = 300, Height = 200 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();

            Assert.That(curve.Focus(NavigationMethod.Tab), Is.True);
            HeadlessTestHelpers.Render();
            Assert.That(PixelsDrawnNearTheEdge(window, curve), Is.Empty);

            Press(window, Key.Tab, PhysicalKey.Tab);
            HeadlessTestHelpers.Render();
            Assert.That(PixelsDrawnNearTheEdge(window, curve), Is.Empty);
        }
        finally
        {
            window.Close();
        }
    }

    private static PixelPoint[] PixelsDrawnNearTheEdge(Window window, EasingCurveEditor curve)
    {
        using WriteableBitmap frame = window.CaptureRenderedFrame()!;
        int width = (int)curve.Bounds.Width;
        int height = (int)curve.Bounds.Height;
        return
        [
            .. from y in Enumerable.Range(0, height)
               from x in Enumerable.Range(0, width)
               where Math.Min(Math.Min(x, width - 1 - x), Math.Min(y, height - 1 - y)) < 3
               let point = new PixelPoint(x, y)
               where HeadlessTestHelpers.ReadPixel(frame, point) != (0, 0, 0)
               select point
        ];
    }

    [AvaloniaTest]
    public void The_arrow_keys_keep_X_inside_the_curve_and_let_Y_overshoot()
    {
        var curve = new EasingCurveEditor { Easing = new SplineEasing(0.05f, 0.95f, 0.75f, 0.9f) };
        curve.Editing += (_, e) => curve.Easing = e.NewValue;
        var window = new Window { Content = curve, Width = 300, Height = 200 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Assert.That(curve.Focus(NavigationMethod.Tab), Is.True);

            Press(window, Key.Left, PhysicalKey.ArrowLeft, RawInputModifiers.Shift);
            Press(window, Key.Up, PhysicalKey.ArrowUp, RawInputModifiers.Shift);

            var spline = (SplineEasing)curve.Easing!;
            Assert.Multiple(() =>
            {
                Assert.That(spline.X1, Is.Zero);
                Assert.That(spline.Y1, Is.EqualTo(1.05f).Within(0.0001f));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [Test]
    public void Only_a_curve_with_handles_to_move_takes_focus()
    {
        var curve = new EasingCurveEditor();
        Assert.That(curve.Focusable, Is.False);

        curve.Easing = new SplineEasing(0.25f, 0.1f, 0.25f, 1f);
        Assert.That(curve.Focusable, Is.True);

        curve.IsReadOnly = true;
        Assert.That(curve.Focusable, Is.False);
    }

    [AvaloniaTest]
    public void Assistive_technology_hears_the_values_of_the_control_points()
    {
        var curve = new EasingCurveEditor { Easing = new SplineEasing(0.25f, 0.1f, 0.75f, 0.9f) };
        var window = new Window { Content = curve, Width = 300, Height = 200 };
        try
        {
            window.Show();
            AutomationPeer peer = ControlAutomationPeer.CreatePeerForElement(curve);

            Assert.Multiple(() =>
            {
                Assert.That(peer.GetName(), Is.EqualTo(Strings.Easing));
                Assert.That(peer.GetHelpText(), Does.Contain(0.25f.ToString(CultureInfo.CurrentCulture)));
                Assert.That(peer.GetHelpText(), Does.Contain(0.9f.ToString(CultureInfo.CurrentCulture)));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void Assistive_technology_hears_which_control_point_the_arrow_keys_move()
    {
        var curve = new EasingCurveEditor { Easing = new SplineEasing(0.25f, 0.1f, 0.75f, 0.9f) };
        curve.Editing += (_, e) => curve.Easing = e.NewValue;
        var window = new Window { Content = curve, Width = 300, Height = 200 };
        try
        {
            window.Show();
            AutomationPeer peer = ControlAutomationPeer.CreatePeerForElement(curve);
            Assert.That(curve.Focus(NavigationMethod.Tab), Is.True);
            Assert.That(peer.GetHelpText(), Does.StartWith(Strings.EasingCurve_FirstSelected));

            var announced = new List<string?>();
            peer.PropertyChanged += (_, e) =>
            {
                if (e.Property == AutomationElementIdentifiers.HelpTextProperty)
                    announced.Add(e.NewValue as string);
            };

            Press(window, Key.Tab, PhysicalKey.Tab);

            Assert.That(peer.GetHelpText(), Does.StartWith(Strings.EasingCurve_SecondSelected));
            Assert.That(announced, Is.EqualTo(new[] { peer.GetHelpText() }));

            Press(window, Key.Up, PhysicalKey.ArrowUp);

            Assert.That(announced, Has.Count.EqualTo(2), "the values changed");
            Assert.That(announced[1], Is.EqualTo(peer.GetHelpText()));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void Assistive_technology_hears_changes_that_do_not_come_from_the_keyboard()
    {
        var spline = new SplineEasing(0.25f, 0.1f, 0.75f, 0.9f);
        var curve = new EasingCurveEditor { Easing = spline };
        var window = new Window { Content = curve, Width = 300, Height = 200 };
        try
        {
            window.Show();
            AutomationPeer peer = ControlAutomationPeer.CreatePeerForElement(curve);
            var announced = new List<string?>();
            peer.PropertyChanged += (_, e) =>
            {
                if (e.Property == AutomationElementIdentifiers.HelpTextProperty)
                    announced.Add(e.NewValue as string);
            };

            spline.X1 = 0.5f;
            Assert.That(announced, Has.Count.EqualTo(1), "the spline changed in place");
            Assert.That(announced[^1], Is.EqualTo(peer.GetHelpText()));

            curve.Easing = spline = new SplineEasing(0.3f, 0.2f, 0.6f, 0.8f);
            Assert.That(announced, Has.Count.EqualTo(2), "another spline took its place");
            Assert.That(announced[^1], Is.EqualTo(peer.GetHelpText()));

            Point handle = ToWindow(window, curve, 0.6, 0.8);
            TimelineTestHost.WaitForHitTest(window, curve, handle);
            window.MouseMove(handle);
            window.MouseDown(handle, MouseButton.Left);
            window.MouseUp(handle, MouseButton.Left);
            // The press focuses the curve first, which selects the first handle on the way.
            Assert.That(announced[^1], Does.StartWith(Strings.EasingCurve_SecondSelected), "a press selected a handle");
        }
        finally
        {
            window.Close();
        }
    }

    private static void Press(Window window, Key key, PhysicalKey physical, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        window.KeyPress(key, modifiers, physical, null);
        window.KeyRelease(key, modifiers, physical, null);
    }

    [AvaloniaTest]
    public void Read_only_curve_editor_draws_the_spline_without_handles()
    {
        // Magenta reads the same in RGBA and BGRA frames, and only the handles use it.
        var curve = new EasingCurveEditor
        {
            Easing = new SplineEasing(0.25f, 0.1f, 0.25f, 1f),
            HandleBrush = new SolidColorBrush(Color.FromRgb(255, 0, 255)),
            IsReadOnly = true
        };
        var window = new Window { Content = curve, Width = 300, Height = 200 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(2);
            Assert.That(HandlePixels(window), Is.Zero);

            // The same curve draws its handles once it can be edited, so the count above would have seen them.
            curve.IsReadOnly = false;
            HeadlessTestHelpers.Render(2);
            Assert.That(HandlePixels(window), Is.GreaterThan(20));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void Read_only_curve_editor_ignores_handle_drags()
    {
        var spline = new SplineEasing(0.25f, 0.1f, 0.25f, 1f);
        var curve = new EasingCurveEditor { Easing = spline, IsReadOnly = true };
        int events = 0;
        curve.Editing += (_, _) => events++;
        curve.Edited += (_, _) => events++;
        var window = new Window { Content = curve, Width = 300, Height = 200 };
        try
        {
            window.Show();
            Point start = ToWindow(window, curve, 0.25, 0.1);
            TimelineTestHost.WaitForHitTest(window, curve, start);

            Drag(window, start, ToWindow(window, curve, 0.6, 0.6));
            Assert.That(events, Is.Zero);

            // The same gesture edits once the editor is writable, so the drag above did reach the handle.
            curve.IsReadOnly = false;
            Drag(window, start, ToWindow(window, curve, 0.6, 0.6));
            Assert.That(events, Is.GreaterThan(0));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void Becoming_read_only_mid_drag_confirms_the_drag_and_releases_the_pointer()
    {
        var spline = new SplineEasing(0.25f, 0.1f, 0.25f, 1f);
        var curve = new EasingCurveEditor { Easing = spline };
        var commits = new List<EasingCurveEditedEventArgs>();
        int captureLost = 0;
        curve.Editing += (_, e) => curve.Easing = e.NewValue;
        curve.Edited += (_, e) => commits.Add(e);
        curve.PointerCaptureLost += (_, _) => captureLost++;
        var window = new Window { Content = curve, Width = 300, Height = 200 };
        try
        {
            window.Show();
            Point start = ToWindow(window, curve, 0.25, 0.1);
            TimelineTestHost.WaitForHitTest(window, curve, start);

            window.MouseMove(start);
            window.MouseDown(start, MouseButton.Left);
            Point moved = ToWindow(window, curve, 0.5, 0.5);
            window.MouseMove(moved);
            curve.IsReadOnly = true;

            Assert.Multiple(() =>
            {
                Assert.That(curve.IsDragging, Is.False);
                Assert.That(captureLost, Is.EqualTo(1), "Ending the drag must release the pointer before the button is.");
                Assert.That(commits, Has.Count.EqualTo(1));
                Assert.That(commits[0].OldValue, Is.SameAs(spline));
            });

            window.MouseUp(moved, MouseButton.Left);
            Assert.That(commits, Has.Count.EqualTo(1));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void Spline_subclasses_are_drawn_without_handles_and_not_dragged()
    {
        var curve = new EasingCurveEditor
        {
            Easing = new DerivedSpline(),
            HandleBrush = new SolidColorBrush(Color.FromRgb(255, 0, 255))
        };
        int events = 0;
        curve.Editing += (_, _) => events++;
        curve.Edited += (_, _) => events++;
        var window = new Window { Content = curve, Width = 300, Height = 200 };
        try
        {
            window.Show();
            Point start = ToWindow(window, curve, 0.25, 0.1);
            TimelineTestHost.WaitForHitTest(window, curve, start);

            Drag(window, start, ToWindow(window, curve, 0.6, 0.6));
            Assert.That(events, Is.Zero, "A drag step would turn the subclass into a plain SplineEasing.");
            Assert.That(HandlePixels(window), Is.Zero, "Handles would invite a drag that does nothing.");

            // A plain spline with the same control points is dragged by the same gesture.
            curve.Easing = new SplineEasing(0.25f, 0.1f, 0.25f, 1f);
            HeadlessTestHelpers.Render(2);
            Assert.That(HandlePixels(window), Is.GreaterThan(20));
            Drag(window, start, ToWindow(window, curve, 0.6, 0.6));
            Assert.That(events, Is.GreaterThan(0));
        }
        finally
        {
            window.Close();
        }
    }

    // Any magenta tint, so that handles drawn half-transparent count too; it reads the same in RGBA and BGRA frames.
    private static int HandlePixels(Window window)
    {
        var (pixels, rowBytes, size) = HeadlessTestHelpers.CaptureFramePixels(window);
        int count = 0;
        for (int y = 0; y < size.Height; y++)
        {
            for (int x = 0; x < size.Width; x++)
            {
                int i = y * rowBytes + x * 4;
                if (pixels[i] - pixels[i + 1] > 60 && pixels[i + 2] - pixels[i + 1] > 60)
                    count++;
            }
        }
        return count;
    }

    private static void Drag(Window window, Point from, Point to)
    {
        window.MouseMove(from);
        window.MouseDown(from, MouseButton.Left);
        window.MouseMove(to);
        window.MouseUp(to, MouseButton.Left);
        HeadlessTestHelpers.Settle();
    }

    // Maps an easing coordinate inside the unit square, while the curve stays within [0, 1],
    // to a window position.
    private static Point ToWindow(Window window, EasingCurveEditor curve, double x, double y)
    {
        Rect plot = new Rect(curve.Bounds.Size).Deflate(PlotInset);
        var local = new Point(plot.X + x * plot.Width, plot.Bottom - y * plot.Height);
        return curve.TranslatePoint(local, window)!.Value;
    }

    // An EasingEditor for the property in a window that is not shown yet, with History recording its edits.
    private sealed class CurveEditorScope : IDisposable
    {
        private readonly PropertyEditorViewModel _vm;
        private readonly HistoryScope _history;

        public CurveEditorScope(EasingHolder holder, IProperty<Easing> property, double height)
        {
            (_vm, Control control) = CreateControl(new EnginePropertyAdapter<Easing>(property, holder));
            _history = new HistoryScope(holder);
            _vm.Accept(ServiceVisitor.For(_history.History));
            Editor = (EasingEditor)control;
            Window = new Window { Content = Editor, Width = 480, Height = height };
        }

        public EasingEditor Editor { get; }

        public Window Window { get; }

        public HistoryManager History => _history.History;

        public void Dispose()
        {
            _history.Dispose();
            _vm.Dispose();
        }
    }

    [SuppressResourceClassGeneration]
    public sealed class EasingHolder : EngineObject
    {
        public EasingHolder() => ScanProperties<EasingHolder>();

        public IExpressionProperty<Easing> Curve { get; } = Property.CreateExpression<Easing>(new LinearEasing());

        public IExpressionProperty<SplineEasing> Spline { get; } = Property.CreateExpression(new SplineEasing());

        // ScanProperties builds the validator from the property's attributes.
        [NoOvershoot]
        public IExpressionProperty<Easing> Bounded { get; } = Property.CreateExpression<Easing>(new SplineEasing(0.25f, 0.1f, 0.25f, 1f));
    }

    public sealed class NoOvershootAttribute : ValidationAttribute
    {
        public override bool IsValid(object? value)
            => value is not (SplineEasing { Y1: > 1 } or SplineEasing { Y2: > 1 } or ElasticEaseOut);
    }

    [Display(Name = "Custom wave", Description = "A registered test easing")]
    public sealed class DisplayedEasing : Easing
    {
        public override float Ease(float progress) => progress;
    }

    public abstract class AbstractEasing : Easing;

    public sealed class ParameterizedEasing(float scale) : Easing
    {
        public override float Ease(float progress) => progress * scale;
    }

    public sealed class ScaledEasing(float scale) : Easing
    {
        public override float Ease(float progress) => progress * scale;

        public override Easing Copy() => new ScaledEasing(scale);

        public override bool ValuesEqual(Easing? other) => other is ScaledEasing scaled && scaled.Scale == scale;

        private float Scale => scale;
    }

    public sealed class DerivedSpline() : SplineEasing(0.25f, 0.1f, 0.25f, 1f);

    public sealed class ThrowingEasing : Easing
    {
        public ThrowingEasing() => throw new InvalidOperationException("The extension is not ready.");

        public override float Ease(float progress) => progress;
    }
}
