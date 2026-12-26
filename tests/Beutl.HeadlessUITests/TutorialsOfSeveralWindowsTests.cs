using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Editor.Services;
using Beutl.Graphics.Shapes;
using Beutl.Services.PrimitiveImpls;
using Beutl.Services.Tutorials;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Beutl.Views.Tutorial;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.HeadlessUITests;

// A tutorial acts in the main window in which it was started, whichever one the user goes to, and ends with that window (#5304).
// There is one at a time in the whole process.
[TestFixture, NonParallelizable]
public sealed class TutorialsOfSeveralWindowsTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    [AvaloniaTest]
    public async Task A_tutorial_goes_on_in_its_window_until_that_one_closes()
    {
        await using ShownMainWindows windows = await StartAsync(3);
        (MainViewModel first, MainViewModel own, MainViewModel last) = (windows[0], windows[1], windows[2]);
        EditViewModel firstEditor = await OpenProjectAsync(first, "first"),
            ownEditor = await OpenProjectAsync(own, "own");
        await ChooseTutorialAsync(windows, own);
        windows.GoTo(last);
        AssertRunsIn(own, "scene-add-ellipse");

        await AddEllipseAsync(firstEditor);
        AssertRunsIn(own, "scene-add-ellipse");

        await windows.CloseAsync(first);
        await AddEllipseAsync(ownEditor);
        AssertRunsIn(own, "scene-select-element");
        ownEditor.GetRequiredService<IEditorSelection>().Select(ownEditor.Scene.Children.Single());
        AssertRunsIn(own, "scene-element-properties");

        await windows.CloseAsync(own);
        Assert.Multiple(() =>
        {
            Assert.That(windows.Tutorials.GetCurrentState(), Is.Null);
            Assert.That(windows.Tutorials.IsTutorialCompleted(TimelineBasicsTutorial.TutorialId), Is.False);
            Assert.That(ShowsTutorial(windows, last), Is.False);
        });

        // An extension says nothing of a window, and means the one that the user is in.
        EditViewModel lastEditor = await OpenProjectAsync(last, "last");
        await windows.Tutorials.StartTutorial(TimelineBasicsTutorial.TutorialId).WaitAsync(s_timeout);
        AssertRunsIn(last, "scene-add-ellipse");
        await AddEllipseAsync(lastEditor);
        AssertRunsIn(last, "scene-select-element");

        void AssertRunsIn(MainViewModel window, string step)
        {
            HeadlessTestHelpers.Render(2);
            Assert.Multiple(() =>
            {
                Assert.That(windows.Tutorials.GetCurrentState()?.CurrentStep.Id, Is.EqualTo(step));
                foreach (MainViewModel shown in new[] { first, own, last }.Where(windows.Runtime.IsOpen))
                    Assert.That(ShowsTutorial(windows, shown), Is.EqualTo(shown == window));
            });
        }
    }

    // The step that it was on no longer follows its scene, whose ellipse would move the new one on.
    [AvaloniaTest]
    public async Task A_tutorial_that_is_started_in_another_window_takes_the_place_of_the_one_that_runs()
    {
        await using ShownMainWindows windows = await StartAsync(2);
        (MainViewModel first, MainViewModel second) = (windows[0], windows[1]);
        EditViewModel firstEditor = await OpenProjectAsync(first, "first");
        await OpenProjectAsync(second, "second");
        await ChooseTutorialAsync(windows, first);
        Assert.That(ShowsTutorial(windows, first), Is.True);

        await ChooseTutorialAsync(windows, second);
        await AddEllipseAsync(firstEditor);

        Assert.Multiple(() =>
        {
            Assert.That(windows.Tutorials.GetCurrentState()?.CurrentStep.Id, Is.EqualTo("scene-add-ellipse"));
            Assert.That(ShowsTutorial(windows, first), Is.False);
            Assert.That(ShowsTutorial(windows, second), Is.True);
        });
    }

    // Without a project it makes one, which takes a while.
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task A_tutorial_makes_its_project_in_its_window(bool closes)
    {
        await using ShownMainWindows windows = await StartAsync(2);
        (MainViewModel other, MainViewModel own) = (windows[0], windows[1]);
        TaskCompletionSource opening = new(),
            opened = new();
        own.ProjectService.Opened += _ =>
        {
            opening.SetResult();
            return opened.Task;
        };
        windows.GoTo(own);

        Task starting = windows.Tutorials.StartTutorial(
            TimelineBasicsTutorial.TutorialId,
            autoFulfillPrerequisites: true
        );
        await opening.Task.WaitAsync(s_timeout);
        windows.GoTo(other);
        if (closes)
            windows.WindowOf(own).Close();
        opened.SetResult();
        await starting.WaitAsync(s_timeout);
        if (closes)
            await windows.CloseAsync(own);
        HeadlessTestHelpers.Render(2);

        Assert.Multiple(() =>
        {
            Assert.That(windows.Tutorials.GetCurrentState() is not null, Is.EqualTo(!closes));
            Assert.That(own.ProjectService.CurrentProject.Value is not null, Is.EqualTo(!closes));
            Assert.That(other.ProjectService.CurrentProject.Value, Is.Null);
            Assert.That(ShowsTutorial(windows, other), Is.False);
            if (!closes)
                Assert.That(ShowsTutorial(windows, own), Is.True);
        });

        // The window that has closed is no longer the one of the tutorials.
        if (closes)
        {
            await OpenProjectAsync(other, "other");
            await windows.Tutorials.StartTutorial(TimelineBasicsTutorial.TutorialId).WaitAsync(s_timeout);
            Assert.That(ShowsTutorial(windows, other), Is.True);
        }
    }

    private static async Task<ShownMainWindows> StartAsync(int count)
    {
        ShownMainWindows windows = await ShownMainWindows.StartAsync(count, withViews: true, asInApp: true);
        foreach (TutorialDefinition tutorial in new DefaultTutorialExtension(windows.Tutorials).GetTutorials())
            windows.Tutorials.Register(tutorial);
        return windows;
    }

    private static async Task<EditViewModel> OpenProjectAsync(MainViewModel window, string name)
    {
        await TwoMainWindows.OpenProjectAsync(window, TwoMainWindows.WriteProject(name));
        HeadlessTestHelpers.Render(2);
        return TwoMainWindows.EditorOf(window);
    }

    // As the user does, in the list that window shows.
    private static async Task ChooseTutorialAsync(ShownMainWindows windows, MainViewModel window)
    {
        window.MenuBar.ShowTutorials.Execute();
        Button? choice = null;
        await HeadlessTestHelpers.WaitUntilAsync(
            () =>
            {
                HeadlessTestHelpers.Render();
                choice = windows
                    .WindowOf(window)
                    .GetVisualDescendants()
                    .OfType<TutorialListDialog>()
                    .SelectMany(list => list.GetVisualDescendants())
                    .OfType<Button>()
                    .FirstOrDefault(button => Equals(button.Tag, TimelineBasicsTutorial.TutorialId));
                return choice is not null;
            },
            s_timeout,
            "The list of the tutorials does not show."
        );

        choice!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await HeadlessTestHelpers.WaitUntilAsync(
            () =>
            {
                HeadlessTestHelpers.Render();
                return ShowsTutorial(windows, window);
            },
            s_timeout,
            "The tutorial does not start in its window."
        );
    }

    private static async Task AddEllipseAsync(EditViewModel editor)
    {
        await TestShell.AddElementAsync(
            editor,
            static () => new EllipseShape(),
            MediaTime.Zero,
            MediaTime.FromSeconds(1)
        );
        HeadlessTestHelpers.Render(2);
    }

    private static bool ShowsTutorial(ShownMainWindows windows, MainViewModel window) =>
        MainWindows
            .FindMainView(windows.WindowOf(window))!
            .FindControl<TutorialOverlay>("TutorialOverlayPanel")!
            .IsVisible;
}
