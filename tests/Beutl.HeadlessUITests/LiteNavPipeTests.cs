using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class LiteNavPipeTests
{
    // The selection pipe of the radio button themes grows from its middle the way the tab strip item's does: drawn 16
    // long when checked, 12 while pressed and not at all otherwise, while its layout size stays put.
    [AvaloniaTest]
    [TestCase("LiteNavRadioButton", false)]
    [TestCase("LiteNavVerticalRadioButton", true)]
    public async Task The_pipe_is_drawn_16_long_when_checked_and_12_while_pressed(string theme, bool vertical)
    {
        var button = new RadioButton
        {
            Theme = (ControlTheme)Application.Current!.FindResource(theme)!,
            Content = "Tab",
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(10),
        };
        var window = new Window
        {
            Content = button,
            Width = 200,
            Height = 200,
            Background = Brushes.White,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Rectangle pipe = button
                .GetVisualDescendants()
                .OfType<Rectangle>()
                .Single(r => r.Name == "PART_SelectedPipe");

            button.IsChecked = true;
            HeadlessTestHelpers.Render();
            // Laid out at full length from the first frame it shows, before it has grown.
            Size size = pipe.Bounds.Size;
            Assert.That(vertical ? size.Height : size.Width, Is.EqualTo(16));
            await UntilDrawn(16);
            Assert.That(pipe.Bounds.Size, Is.EqualTo(size), "The pipe's layout changed.");

            Point center = HeadlessTestHelpers.Center(button, window);
            window.MouseDown(center, MouseButton.Left);
            await UntilDrawn(12);
            Assert.That(pipe.Bounds.Size, Is.EqualTo(size), "The pipe's layout changed.");
            window.MouseUp(center, MouseButton.Left);
            await UntilDrawn(16);

            button.IsChecked = false;
            await UntilDrawn(0);

            Task UntilDrawn(int length) =>
                HeadlessTestHelpers.WaitUntilAsync(
                    () => Math.Abs(DrawnLength(window, pipe, vertical) - length) <= 1,
                    message: $"The pipe was drawn {DrawnLength(window, pipe, vertical)} long instead of {length}."
                );
        }
        finally
        {
            window.Close();
        }
    }

    // The run of non-white pixels along the pipe's middle line, in a new frame.
    private static int DrawnLength(Window window, Rectangle pipe, bool vertical)
    {
        HeadlessTestHelpers.Render();
        using WriteableBitmap frame = window.CaptureRenderedFrame()
            ?? throw new InvalidOperationException("The window has not rendered a frame.");
        Point center = HeadlessTestHelpers.Center(pipe, window);
        int count = 0;
        for (int i = -20; i <= 20; i++)
        {
            var point = vertical
                ? new PixelPoint((int)center.X, (int)center.Y + i)
                : new PixelPoint((int)center.X + i, (int)center.Y);
            (int r, int g, int b) = HeadlessTestHelpers.ReadPixel(frame, point);
            if (r + g + b < 600)
                count++;
        }

        return count;
    }
}
