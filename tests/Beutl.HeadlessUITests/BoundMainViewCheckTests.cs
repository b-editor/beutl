using Avalonia;
using Avalonia.Headless.NUnit;
using Beutl.Views;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class BoundMainViewCheckTests
{
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void A_view_left_bound_to_the_shell_fails_the_test_and_is_released(bool throughItsWindow)
    {
        var window = new MacWindow();
        var view = (MainView)window.Content!;
        StyledElement bound = throughItsWindow ? window : view;
        bound.DataContext = TestShell.MainViewModel;
        var check = new BoundMainViewCheckAttribute();
        try
        {
            Assert.That(view.DataContext, Is.SameAs(TestShell.MainViewModel));

            Assert.Throws<AssertionException>(() => check.AfterTest(null!));

            Assert.That(view.DataContext, Is.Null);
            Assert.DoesNotThrow(() => check.AfterTest(null!), "Only the test that left it fails.");
        }
        finally
        {
            bound.DataContext = view.DataContext = null;
        }
    }
}
