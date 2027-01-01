using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Animation.Easings;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.Helpers;
using Beutl.Language;
using Beutl.Testing.Headless;
using static Beutl.HeadlessUITests.EasingListHelper;

namespace Beutl.HeadlessUITests;

// The list of easings, which is the same wherever one is chosen.
[TestFixture]
public sealed class EasingPickerTests
{
    [AvaloniaTest]
    public void A_way_is_taken_at_once_and_keeps_the_kind()
    {
        using var host = new PickerHost(new LinearEasing());
        EasingPicker picker = host.Picker;
        Assert.That((Ways(picker).SelectedIndex, ChosenKind(picker), Kinds(picker).Length),
            Is.EqualTo((0, GraphicsStrings.LinearEasing, 4)));

        ChooseWay(picker, EasingWay.Out);
        Assert.That(picker.Value, Is.InstanceOf<CubicEaseOut>());
        Assert.That((ChosenKind(picker), Kinds(picker).Length), Is.EqualTo((GraphicsStrings.CubicEaseOut, 10)));
        // The name is on the card, and a tooltip with it would hide the cards below.
        TextBlock name = Kinds(picker).Single(kind => kind.IsChecked == true).GetVisualDescendants().OfType<TextBlock>().Single();
        Assert.That((name.Text, ToolTip.GetTip(name)), Is.EqualTo((EasingFamilies.GetFamily(GraphicsStrings.CubicEaseOut), (object?)null)));

        ChooseKind(picker, typeof(ElasticEaseOut));
        ChooseWay(picker, EasingWay.InOut);
        Assert.That(picker.Value, Is.InstanceOf<ElasticEaseInOut>());

        // The way back has the kind that was there, too.
        ChooseWay(picker, null);
        Assert.That(picker.Value, Is.InstanceOf<LinearEasing>());
        ChooseWay(picker, EasingWay.In);
        Assert.That(picker.Value, Is.InstanceOf<ElasticEaseIn>());
        Assert.That(host.Confirmed, Is.EqualTo(new[]
        {
            typeof(CubicEaseOut), typeof(ElasticEaseOut), typeof(ElasticEaseInOut), typeof(LinearEasing), typeof(ElasticEaseIn),
        }));
    }

    // Each of these ends flat at the top edge.
    [AvaloniaTest]
    public void The_strokes_on_the_cards_have_their_whole_width()
    {
        using var host = new PickerHost(new CubicEaseOut());
        host.Window.SetRenderScaling(2);
        HeadlessTestHelpers.Render(3);
        using var frame = host.Window.CaptureRenderedFrame()!;
        foreach (Type type in new[] { typeof(CubicEaseOut), typeof(QuarticEaseOut), typeof(QuinticEaseOut), typeof(ExponentialEaseOut) })
        {
            EasingGraph curve = Kinds(host.Picker).Single(kind => ((EasingItem)kind.Tag!).Type == type)
                .GetVisualDescendants().OfType<EasingGraph>().Single();
            Assert.That(curve.StrokeThickness, Is.EqualTo(1.5));
            // From the card above it down to below it. The colors depend on the theme.
            int card = ReadAt(curve, -4);
            Assert.That(Enumerable.Range(-6, 14).Count(y => Math.Abs(ReadAt(curve, y) - card) > 120), Is.EqualTo(3), type.Name);
        }

        // In pixels of the screen from the top edge.
        int ReadAt(EasingGraph curve, int y)
        {
            Point edge = curve.TranslatePoint(new Point(curve.Bounds.Width - 2, 0), host.Window)!.Value * host.Window.RenderScaling;
            return HeadlessTestHelpers.ReadPixel(frame, new PixelPoint((int)edge.X, (int)Math.Round(edge.Y) + y)).G;
        }
    }

    [AvaloniaTest]
    public void Trying_a_way_does_not_lose_the_values_of_a_spring_or_a_spline()
    {
        using var host = new PickerHost(new SpringEasing(2, 50, 4, 1));
        EasingPicker picker = host.Picker;
        ChooseWay(picker, EasingWay.In);
        ChooseWay(picker, EasingWay.Out);
        ChooseWay(picker, null);
        Assert.That(picker.Value!.ValuesEqual(new SpringEasing(2, 50, 4, 1)), Is.True);
        Assert.That(Part(picker, "PART_SpringPanel").IsEffectivelyVisible, Is.True);

        picker.Value = new SplineEasing(0.1f, 0.9f, 0.2f, 1.3f);
        ChooseWay(picker, EasingWay.In);
        ChooseWay(picker, null);
        Assert.That(picker.Value!.ValuesEqual(new SplineEasing(0.1f, 0.9f, 0.2f, 1.3f)), Is.True);
    }

    // The handles and the values are on the page of the kinds.
    [AvaloniaTest]
    public void A_spline_starts_from_the_curve_that_is_there_and_shows_its_handles()
    {
        using var host = new PickerHost(new CubicEaseOut());
        EasingPicker picker = host.Picker;
        Control curve = Part(picker, "PART_Curve");
        Assert.That(curve.IsEffectivelyVisible, Is.False);

        // The switch has made it linear on the way.
        ChooseWay(picker, null);
        ChooseKind(picker, typeof(SplineEasing));
        Assert.That(curve.IsEffectivelyVisible, Is.True);
        Assert.That(picker.Value, Is.InstanceOf<SplineEasing>());
        Assert.That(picker.Value!.Ease(0.5f), Is.EqualTo(new CubicEaseOut().Ease(0.5f)).Within(0.1));

        // A new keyframe's spline goes straight, which reads as linear until somebody picks the handles.
        picker.Value = new SplineEasing();
        HeadlessTestHelpers.Render(2);
        Assert.That((ChosenKind(picker), curve.IsEffectivelyVisible), Is.EqualTo((GraphicsStrings.LinearEasing, false)));
        ChooseKind(picker, typeof(SplineEasing));
        Assert.That((ChosenKind(picker), curve.IsEffectivelyVisible), Is.EqualTo((GraphicsStrings.SplineEasing, true)));
    }

    [Test]
    public void A_spline_goes_about_the_way_of_the_easing_it_takes_over()
    {
        foreach (Easing easing in new Easing[]
                 {
                     new LinearEasing(), new SplineEasing(), new SineEaseIn(), new QuadraticEaseOut(), new CubicEaseInOut(),
                 })
        {
            SplineEasing spline = EasingFamilies.ToSpline(easing);
            for (int i = 0; i <= 20; i++)
                Assert.That(spline.Ease(i / 20f), Is.EqualTo(easing.Ease(i / 20f)).Within(0.13), $"{easing.GetType().Name} at {i / 20f}");
        }

        Assert.That(EasingFamilies.ToSpline(new BackEaseOut()).Ease(0.6f), Is.GreaterThan(1.1f), "It still goes past the end.");
        // These start and end at no speed that handles could have.
        foreach (Easing easing in new Easing[] { new CircularEaseIn(), new ElasticEaseOut(), new BounceEaseIn(), new HoldEasing() })
        {
            SplineEasing spline = EasingFamilies.ToSpline(easing);
            Assert.That(new[] { spline.Y1, spline.Y2 }, Is.All.InRange(-1, 2), easing.GetType().Name);
        }
    }

    [AvaloniaTest]
    public void Several_easings_that_differ_leave_nothing_chosen_and_a_locked_list_still_shows()
    {
        using var host = new PickerHost(null);
        EasingPicker picker = host.Picker;
        Assert.That((Ways(picker).SelectedIndex, ChosenKind(picker), Kinds(picker).Length), Is.EqualTo((-1, (string?)null, 4)));

        picker.Value = new BackEaseIn();
        picker.IsReadOnly = true;
        HeadlessTestHelpers.Render(2);
        Assert.Multiple(() =>
        {
            Assert.That(ChosenKind(picker), Is.EqualTo(GraphicsStrings.BackEaseIn));
            Assert.That(Ways(picker).IsEnabled, Is.False);
            Assert.That(Kinds(picker).Select(kind => kind.IsEnabled), Is.All.False);
        });
    }

    // The words of the switch are what the choice is made by, so none may end in dots.
    [AvaloniaTest]
    [TestCase("en-US")]
    [TestCase("ja-JP")]
    [TestCase("de-DE")]
    [TestCase("ru-RU")]
    public void The_words_of_the_switch_are_whole_in_every_language(string culture)
    {
        CultureInfo previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            using var host = new PickerHost(new CubicEaseIn());
            HeadlessCapture.SaveIfRequested(host.Window, nameof(EasingPickerTests), $"ways-{culture}");
            Assert.That(
                Ways(host.Picker).GetVisualDescendants().OfType<TextBlock>()
                    .Where(text => text.TextLayout.TextLines[0].HasCollapsed).Select(text => text.Text),
                Is.Empty);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    private static Control Part(EasingPicker picker, string name)
        => picker.GetVisualDescendants().OfType<Control>().Single(control => control.Name == name);

    private sealed class PickerHost : IDisposable
    {
        public PickerHost(Easing? easing)
        {
            Picker = new EasingPicker
            {
                Items = EasingItems.CreateEditorItems(typeof(Easing), TestShell.Library),
                Value = easing,
                Width = EasingPicker.UsualWidth,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
            };
            Picker.ValueConfirmed += (_, e) => Confirmed.Add(((PropertyEditorValueChangedEventArgs<Easing?>)e).NewValue!.GetType());
            Window = new Window { Content = Picker, Width = 340, Height = 420 };
            Window.Show();
            HeadlessTestHelpers.Render(3);
        }

        public EasingPicker Picker { get; }

        public Window Window { get; }

        public List<Type> Confirmed { get; } = [];

        public void Dispose() => Window.Close();
    }
}
