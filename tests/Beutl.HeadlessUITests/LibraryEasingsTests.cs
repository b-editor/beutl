using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Beutl.Animation.Easings;
using Beutl.Controls;
using Beutl.Editor.Components.LibraryTab.ViewModels;
using Beutl.Editor.Components.LibraryTab.Views;
using Beutl.Editor.Components.LibraryTab.Views.LibraryViews;
using Beutl.Services;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class LibraryEasingsTests
{
    // The ones without a family, then each family by the way it is used, as the table reads.
    private static readonly Type[] s_builtInOrder =
    [
        typeof(LinearEasing),
        typeof(HoldEasing),
        typeof(SplineEasing),
        typeof(SpringEasing),
        typeof(SineEaseIn),
        typeof(SineEaseOut),
        typeof(SineEaseInOut),
        typeof(QuadraticEaseIn),
        typeof(QuadraticEaseOut),
        typeof(QuadraticEaseInOut),
        typeof(CubicEaseIn),
        typeof(CubicEaseOut),
        typeof(CubicEaseInOut),
        typeof(QuarticEaseIn),
        typeof(QuarticEaseOut),
        typeof(QuarticEaseInOut),
        typeof(QuinticEaseIn),
        typeof(QuinticEaseOut),
        typeof(QuinticEaseInOut),
        typeof(ExponentialEaseIn),
        typeof(ExponentialEaseOut),
        typeof(ExponentialEaseInOut),
        typeof(CircularEaseIn),
        typeof(CircularEaseOut),
        typeof(CircularEaseInOut),
        typeof(BackEaseIn),
        typeof(BackEaseOut),
        typeof(BackEaseInOut),
        typeof(ElasticEaseIn),
        typeof(ElasticEaseOut),
        typeof(ElasticEaseInOut),
        typeof(BounceEaseIn),
        typeof(BounceEaseOut),
        typeof(BounceEaseInOut),
    ];

    [AvaloniaTest]
    public async Task Easings_show_extension_registrations_until_their_types_unload()
    {
        using var library = new LibraryService();
        using var viewModel = new LibraryTabViewModel(TestShell.FontManager, library, TestShell.Configuration.EditorConfig);
        viewModel.SelectedKind.Value = LibraryKind.Easings;
        var view = new LibraryTabView { DataContext = viewModel };
        using var host = new ControlHost(view, width: 980, height: 990);
        var page = (LibraryPage)view.FindControl<Carousel>("carousel")!.SelectedItem!;
        Assert.That(library.Items, Is.Empty);
        AssertCurves(s_builtInOrder);

        try
        {
            await Task.Run(() => library.RegisterGroup("Extension easings",
                group => group.AddEasing<WaveExtensionEasing>("Wave")));
            AssertCurves([.. s_builtInOrder, typeof(WaveExtensionEasing)]);

            await Task.Run(() => library.AddMultiple("Steps", item => item.BindEasing<SteppedExtensionEasing>()));
            AssertCurves([.. s_builtInOrder, typeof(SteppedExtensionEasing), typeof(WaveExtensionEasing)]);
            HeadlessCapture.SaveIfRequested(page, nameof(LibraryEasingsTests), "extension-easings");
        }
        finally
        {
            await Task.Run(() => TypeUnloadNotifier.NotifyUnloading([typeof(SteppedExtensionEasing), typeof(WaveExtensionEasing)]));
        }

        AssertCurves(s_builtInOrder);

        void AssertCurves(Type[] expected)
        {
            HeadlessTestHelpers.Render(2);
            Assert.That(page.GetVisualDescendants().OfType<LibraryEasingCurve>().Select(curve => curve.Easing?.GetType()),
                Is.EqualTo(expected));
        }
    }

    // Its end is below its highest point then, instead of the part above the end being folded back.
    [AvaloniaTest]
    public void A_graph_gives_a_curve_that_overshoots_the_room_for_it()
    {
        Assert.That(Heights(new LinearEasing()), Is.EqualTo((97, 97)).Within(3));
        (int highest, int end) = Heights(new BackEaseOut());
        Assert.That((highest, end), Is.EqualTo((97, 70)).Within(8));

        // Of the highest point of the curve and of its end, from the bottom.
        static (int Highest, int End) Heights(Easing easing)
        {
            var graph = new EasingGraph { Width = 100, Height = 100, StrokeThickness = 2, BorderBrush = Brushes.White, Easing = easing };
            var window = new Window { Content = graph, Background = Brushes.Black, Width = 120, Height = 120 };
            window.Show();
            HeadlessTestHelpers.Render(2);
            Point origin = graph.TranslatePoint(default, window)!.Value;
            using WriteableBitmap frame = window.CaptureRenderedFrame()!;
            int[] heights = [.. Enumerable.Range(1, 98).Select(x => Enumerable.Range(0, 100)
                .First(y => HeadlessTestHelpers.ReadPixel(frame, new PixelPoint((int)origin.X + x, (int)origin.Y + y)).R > 100))
                .Select(top => 100 - top)];
            window.Close();
            return (heights.Max(), heights[^1]);
        }
    }

    private sealed class SteppedExtensionEasing : Easing
    {
        public override float Ease(float progress) => MathF.Floor(progress * 4) / 4;
    }

    private sealed class WaveExtensionEasing : Easing
    {
        public override float Ease(float progress) => progress + 0.2f * MathF.Sin(progress * MathF.Tau);
    }
}
