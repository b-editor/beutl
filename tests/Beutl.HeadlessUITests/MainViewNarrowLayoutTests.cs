using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Beutl.Views;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class MainViewNarrowLayoutTests
{
    [AvaloniaTest, SetUICulture("ja-JP")]
    public void MainView_TitleBarActionsRemainWithinSixHundredPixels()
    {
        var view = new MainView();
        view.Measure(new Size(600, 420));
        view.Arrange(new Rect(0, 0, 600, 420));

        Control titlebar = view.FindControl<Control>("Titlebar")!;
        Control menu = view.FindControl<Control>("MenuBar")!;
        Control actions = view.FindControl<Control>("TitlebarActions")!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(titlebar.Bounds.Width, Is.LessThanOrEqualTo(600));
            Assert.That(menu.Bounds.Right, Is.LessThanOrEqualTo(actions.Bounds.Left + 1));
            Assert.That(actions.Bounds.Right, Is.LessThanOrEqualTo(titlebar.Bounds.Width + 1));
        }
    }
}
