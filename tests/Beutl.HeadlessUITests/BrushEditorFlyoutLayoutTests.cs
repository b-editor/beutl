using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Engine;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.Media;
using Beutl.PropertyAdapters;
using Beutl.Testing.Headless;
using static Beutl.HeadlessUITests.PropertyEditorTestHost;
using TextBlock = Avalonia.Controls.TextBlock;

namespace Beutl.HeadlessUITests;

[TestFixture]
[NonParallelizable]
public sealed class BrushEditorFlyoutLayoutTests
{
    // Of the tabs, of the fields beside each other, and on the page behind. A name that has a row for itself may be cut.
    [AvaloniaTest]
    public void The_words_of_the_window_are_whole_in_every_language()
    {
        CultureInfo previous = CultureInfo.CurrentUICulture;
        var cut = new List<string>();
        try
        {
            foreach (CultureInfo culture in LocalizeService.Instance.SupportedCultures())
            {
                CultureInfo.CurrentUICulture = culture;
                cut.AddRange(CutWords().Select(text => $"{culture.Name}: {text}"));
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }

        Assert.That(cut, Is.Empty);
    }

    private static List<string?> CutWords()
    {
        var shape = new RectShape();
        using var history = new HistoryScope(shape);
        using var viewModel = new BrushEditorViewModel(
            new SimplePropertyAdapter<Brush?>((SimpleProperty<Brush?>)shape.Fill, shape));
        viewModel.Accept(ServiceVisitor.WithExtensions(history.History));
        var editor = new BrushEditor { DataContext = viewModel };
        var window = new Window { Content = editor, Width = 480, Height = 900 };
        var cut = new List<string?>();
        window.Show();
        try
        {
            HeadlessTestHelpers.Render();
            editor.BrushPreviewButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            HeadlessTestHelpers.Render(3);
            BrushEditorFlyoutPresenter presenter = window.GetVisualDescendants().OfType<BrushEditorFlyoutPresenter>().Single();
            foreach (Brush brush in new Brush[]
            {
                new SolidColorBrush(), new LinearGradientBrush(), new RadialGradientBrush(), new ConicGradientBrush(), new DrawableBrush(), new PerlinNoiseBrush(),
            })
            {
                shape.Fill.Value = brush;
                foreach (bool details in new[] { false, true })
                {
                    presenter.IsDetailsOpen = details;
                    HeadlessTestHelpers.Render(3);
                    cut.AddRange(presenter.GetVisualDescendants().OfType<TextBlock>()
                        .Where(text => text.IsEffectivelyVisible && IsCut(text) && !HasRow(text))
                        .Select(text => text.Text));
                }
            }
        }
        finally
        {
            window.Close();
        }

        return cut;

        static bool IsCut(TextBlock text)
            => text.TextLayout.TextLines.Any(line => line.HasCollapsed) || text.TextLayout.WidthIncludingTrailingWhitespace > text.Bounds.Width + 1;

        static bool HasRow(TextBlock text) => text.FindAncestorOfType<PropertyFieldPanel>() is { Bounds.Width: > 200 };
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void Color_inputs_fit_on_open_and_after_changing_tabs(bool overlayPopups)
    {
        var brush = new LinearGradientBrush();
        brush.GradientStops.Add(new GradientStop(Colors.White, 0));
        brush.GradientStops.Add(new GradientStop(Colors.Black, 1));
        var shape = new RectShape { Fill = { Value = brush } };
        using var history = new HistoryScope(shape);
        using var viewModel = new BrushEditorViewModel(
            new SimplePropertyAdapter<Brush?>((SimpleProperty<Brush?>)shape.Fill, shape));
        viewModel.Accept(ServiceVisitor.WithExtensions(history.History));
        var editor = new BrushEditor
        {
            DataContext = viewModel,
            Width = 360,
            Margin = new Thickness(32),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top
        };
        var window = new Window { Content = editor, Width = 900, Height = 800, RequestedThemeVariant = ThemeVariant.Dark };
        bool previous = TestAppBuilder.HeadlessOptions.OverlayPopups;
        try
        {
            TestAppBuilder.HeadlessOptions.OverlayPopups = overlayPopups;
            window.Show();
            HeadlessTestHelpers.Render();
            editor.BrushPreviewButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            HeadlessTestHelpers.Render(3);
            var presenter = (BrushEditorFlyoutPresenter)window.OpenedPopups.Single().Child!;
            Assert.That(TopLevel.GetTopLevel(presenter) is PopupRoot, Is.EqualTo(!overlayPopups),
                "Exercise the native popup layout path as well as the overlay host.");
            VerifyInputs("gradient");

            Select(1);
            VerifyInputs("solid");
            Select(2);
            Click("ToggleDetailsButton");
            VerifyInputs("gradient-details");
            Select(3);
            Select(1);
            VerifyInputs("image-to-solid");
            Click("PaletteButton");
            Select(2);
            VerifyInputs("palette-to-gradient");
            Click("CloseButton");
            editor.BrushPreviewButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            VerifyInputs("reopened");

            void Select(int kind)
            {
                TabStrip kinds = presenter.GetVisualDescendants().OfType<TabStrip>().Single(tabs => tabs.Name == "KindTabs");
                HeadlessTestHelpers.Click(kinds.ContainerFromIndex(kind)!);
            }

            void Click(string name)
            {
                Button button = presenter.GetVisualDescendants().OfType<Button>().Single(b => b.Name == name);
                HeadlessTestHelpers.Click(button);
            }

            void VerifyInputs(string name)
            {
                HeadlessTestHelpers.Render(3);
                HeadlessCapture.SaveIfRequested(presenter, nameof(BrushEditorFlyoutLayoutTests),
                    $"{(overlayPopups ? "overlay" : "native")}-{name}");
                TextBox[] boxes = [.. presenter.GetVisualDescendants().OfType<TextBox>().Where(box => box.IsEffectivelyVisible)];
                Assert.That(boxes, Has.Length.GreaterThanOrEqualTo(2), name);
                TopLevel root = TopLevel.GetTopLevel(presenter)!;
                Assert.Multiple(() =>
                {
                    foreach (TextBox box in boxes)
                    {
                        var bottom = new Point(box.Bounds.Width, box.Bounds.Height);
                        Point inPresenter = box.TranslatePoint(bottom, presenter)!.Value;
                        Point inRoot = box.TranslatePoint(bottom, root)!.Value;
                        Assert.That(box.Bounds.Height, Is.GreaterThan(0), name);
                        Assert.That(inPresenter.Y, Is.LessThanOrEqualTo(presenter.Bounds.Height), name);
                        Assert.That(inRoot.Y, Is.LessThanOrEqualTo(root.ClientSize.Height), name);
                        Assert.That(inRoot.X, Is.LessThanOrEqualTo(root.ClientSize.Width), name);
                    }
                });
            }
        }
        finally
        {
            window.Close();
            TestAppBuilder.HeadlessOptions.OverlayPopups = previous;
        }
    }
}
