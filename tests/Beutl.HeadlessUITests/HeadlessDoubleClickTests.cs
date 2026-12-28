using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class HeadlessDoubleClickTests
{
    [AvaloniaTest]
    public void A_double_click_counts_to_two_after_a_slow_first_press_and_apart_from_the_clicks_around_it()
    {
        var target = new Border { Background = Brushes.Gray };
        List<int> counts = [];
        target.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(target).Properties.IsLeftButtonPressed) counts.Add(e.ClickCount);
        };
        var window = new Window { Content = target, Width = 100, Height = 100 };
        window.Show();
        HeadlessTestHelpers.Render();
        var point = new Point(50, 50);

        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        // Longer than the time in which two presses are a double click.
        HeadlessTestHelpers.DoubleClick(window, point, afterFirst: () => Thread.Sleep(700));
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);

        Assert.That(counts, Is.EqualTo(new[] { 1, 1, 2, 1 }));
        window.Close();
    }
}
