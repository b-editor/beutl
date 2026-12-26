using Avalonia;
using Avalonia.Threading;
using Beutl.Views;
using NUnit.Framework.Interfaces;

[assembly: Beutl.HeadlessUITests.BoundMainViewCheck]

namespace Beutl.HeadlessUITests;

// Fails the running test when it leaves a MainView bound to the shell, which every test shares (#6143). The view answers the
// shell's commands until its DataContext changes, even in a closed window, and a later test can wait for it forever.
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class BoundMainViewCheckAttribute : Attribute, ITestAction
{
    private static readonly HashSet<MainView> s_bound = [];

    public ActionTargets Targets => ActionTargets.Test;

    // Hears of a view bound through its window too, as the property is inherited.
    public static void Start() =>
        StyledElement.DataContextProperty.Changed.AddClassHandler<MainView>(
            static (view, e) =>
            {
                if (ReferenceEquals(e.NewValue, TestShell.MainViewModel))
                    s_bound.Add(view);
                else
                    s_bound.Remove(view);
            }
        );

    // Avalonia runs no AfterTest when a test throws. What such a test left must not count against this one.
    public void BeforeTest(ITest test) => ReleaseViews();

    public void AfterTest(ITest test)
    {
        if (ReleaseViews())
        {
            Assert.Fail(
                "The test left a MainView bound to TestShell.MainViewModel. Set its DataContext to null before closing its window."
            );
        }
    }

    // Returns whether there was a view to release. A test that runs off the UI thread shows none.
    private static bool ReleaseViews()
    {
        if (s_bound.Count == 0 || !Dispatcher.UIThread.CheckAccess())
            return false;

        foreach (MainView view in s_bound.ToArray())
            view.DataContext = null;

        return true;
    }
}
