using Avalonia.Headless.NUnit;
using Beutl.AgentHost;
using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Sessions;
using Beutl.Controls;
using Beutl.Editor.Components.AgentTab;
using Beutl.Language;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.HeadlessUITests;

// With several main windows open, a notification shows in the window of what it is about, whichever one the user is in, and one
// of the application in the window used last (#5304).
[TestFixture, NonParallelizable]
public sealed class NotificationsOfSeveralWindowsTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    [AvaloniaTest]
    public async Task A_notification_shows_in_the_window_that_it_is_about()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2, withViews: true, asInApp: true);
        (MainViewModel other, MainViewModel own) = (windows[0], windows[1]);
        await TwoMainWindows.OpenProjectAsync(own, TwoMainWindows.WriteProject("own"));
        windows.GoTo(other);

        // A project that cannot be read.
        string broken = TwoMainWindows.WriteProject("broken");
        await File.WriteAllTextAsync(broken, "{");
        Assert.That(await own.ProjectService.EnsureSessionAsync(broken).WaitAsync(s_timeout), Is.Null);
        await AssertShowsInAsync(Strings.Project);

        TwoMainWindows.EditorOf(own).GetRequiredService<INotificationService>().ShowError("editor", "");
        await AssertShowsInAsync("editor");

        // An export that an agent ran for one of its projects.
        using (IObservedExport export = new AgentOutputHost(own.EditorService, new AgentSessionManager())
                   .Begin(TwoMainWindows.EditorOf(own).Scene, "movie.mp4"))
        {
            export.Complete();
        }

        await AssertShowsInAsync(Strings.Completed);

        own.Services.GetRequiredService<INotificationService>().ShowError("window", "");
        await AssertShowsInAsync("window");

        // What a control finds that has no view model with services.
        ControlNotifications.GetOrDefault(windows.WindowOf(own)).ShowError("control", "");
        await AssertShowsInAsync("control");

        async Task AssertShowsInAsync(string title)
        {
            await WaitForAsync(windows, own, title);
            Assert.That(windows.NotificationsIn(other), Does.Not.Contain(title));
        }
    }

    [AvaloniaTest]
    public async Task A_notification_of_the_application_shows_in_the_window_used_last()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2, withViews: true, asInApp: true);
        (MainViewModel first, MainViewModel second) = (windows[0], windows[1]);
        var application = windows.Runtime.AppServices.GetRequiredService<INotificationService>();

        windows.GoTo(first);
        application.ShowInformation("one", "");
        await WaitForAsync(windows, first, "one");
        windows.GoTo(second);
        application.ShowInformation("two", "");
        await WaitForAsync(windows, second, "two");

        Assert.Multiple(() =>
        {
            Assert.That(windows.NotificationsIn(second), Does.Not.Contain("one"));
            Assert.That(windows.NotificationsIn(first), Does.Not.Contain("two"));
        });
    }

    // The close of a window is accepted before it has drained, and what it would show from then on would go with it.
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task A_notification_of_a_window_that_has_closed_shows_in_the_other_one(bool hasDrained)
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2, withViews: true, asInApp: true);
        (MainViewModel other, MainViewModel closed) = (windows[0], windows[1]);
        await TwoMainWindows.OpenProjectAsync(closed, TwoMainWindows.WriteProject("closed"));
        INotificationService project = closed.ProjectService.Notifications;
        INotificationService editor = TwoMainWindows.EditorOf(closed).GetRequiredService<INotificationService>();
        TaskCompletionSource drain = windows.HoldDrain(closed);
        windows.WindowOf(closed).Close();
        await HeadlessTestHelpers.WaitUntilAsync(() => !windows.Runtime.IsOpen(closed), s_timeout);
        Assert.That(windows.WindowOf(closed).IsVisible, Is.True);
        if (hasDrained)
        {
            drain.SetResult();
            await windows.CloseAsync(closed);
        }

        project.ShowError("project", "");
        editor.ShowError("editor", "");

        await WaitForAsync(windows, other, "project");
        await WaitForAsync(windows, other, "editor");
        Assert.That(windows.NotificationsIn(closed), Does.Not.Contain("project").And.Not.Contain("editor"));
    }

    [AvaloniaTest]
    public async Task Without_a_window_whoever_shows_a_notification_hears_of_it()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1, withViews: true, asInApp: true);
        MainViewModel only = windows[0];
        INotificationService project = only.ProjectService.Notifications;
        var application = windows.Runtime.AppServices.GetRequiredService<INotificationService>();
        await windows.CloseAsync(only);
        await windows.WaitForAsync("exit");

        var failed = new List<string>();
        project.ShowError("project", "", onShowFailed: () => failed.Add("project"));
        application.ShowError("application", "", onShowFailed: () => failed.Add("application"));

        await HeadlessTestHelpers.WaitUntilAsync(() => failed.Count == 2, s_timeout, "A notification is lost.");
        Assert.That(failed, Is.EquivalentTo(new[] { "project", "application" }));
    }

    // A turn of an agent that no open editor is there for, as one it began by itself after its tab had closed (#6237).
    [AvaloniaTest]
    public async Task An_agent_turn_without_an_editor_shows_in_the_window_of_its_project()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2, withViews: true, asInApp: true);
        (MainViewModel other, MainViewModel own) = (windows[0], windows[1]);
        string file = TwoMainWindows.WriteProject("agent");
        await TwoMainWindows.OpenProjectAsync(own, file);
        windows.GoTo(other);
        IAgentWorkspaceHost host = own.EditorService.AgentWorkspaceHost!;

        host.ThreadSessions.ForProject(file).NotifyActivity(host, editor: null, Guid.NewGuid(), "Render the intro",
            DateTimeOffset.UtcNow, AgentThreadNotificationKind.Approval);

        await WaitForAsync(windows, own, AgentStrings.NotificationApproval);
        Assert.That(windows.NotificationsIn(other), Does.Not.Contain(AgentStrings.NotificationApproval));
    }

    private static Task WaitForAsync(ShownMainWindows windows, MainViewModel window, string title)
        => HeadlessTestHelpers.WaitUntilAsync(
            () => windows.NotificationsIn(window).Contains(title), s_timeout, $"'{title}' does not show in its window.");
}
