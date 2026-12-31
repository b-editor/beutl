using System.Collections.Immutable;
using System.Reactive.Subjects;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Editor.Components.OutputTab;
using Beutl.Language;
using Beutl.Pages.SettingsPages;
using Beutl.Services.ExportNotifications;
using Beutl.Testing.Headless;
using Beutl.ViewModels.Export;
using Beutl.ViewModels.SettingsPages;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

// What the system tells of exports while the user is in another app, with a system of the test's own.
[TestFixture, NonParallelizable]
[SetUICulture("en-US")]
public sealed class ExportNotificationTests
{
    [AvaloniaTest]
    public async Task An_export_is_told_of_when_it_has_ended_and_a_click_opens_what_came_of_it()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("notice-one");
        using var system = new FakeSystem(harness);
        await harness.NameSoundAsync("song.mp3");
        TaskCompletionSource release = harness.Hold();
        harness.Panel.Export();
        await harness.WaitUntilHalfWayAsync();
        Assert.That((system.Prepared, system.Shown.Count), Is.EqualTo((1, 0)), "asked for the permission while the user is there");

        release.SetResult();
        await harness.WaitUntilIdleAsync();
        SystemNotification notification = system.Shown.Single();
        Assert.That(
            (notification.Title, notification.Body, notification.Button, notification.ButtonNeedsBeutl),
            Is.EqualTo((ExportStrings.Notification_Completed, "song.mp3", ExportStrings.OpenFolder, false)));

        await system.ClickAsync(notification);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(system.BroughtToFront, Is.EqualTo(1));
            Assert.That((harness.Panel.IsOpen.Value, harness.Panel.Page.Value), Is.EqualTo((true, ExportPage.Result)));
            Assert.That(harness.Panel.LastJob.Value?.Title.Value, Is.EqualTo("song.mp3"));
        }
    }

    [AvaloniaTest]
    public async Task A_queue_is_told_of_once_and_a_failure_in_it_at_once()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("notice-queue");
        using var system = new FakeSystem(harness);
        foreach (string file in (string[])["a.mp3", "b.mp3", "c.mp3"]) await harness.AddSoundAsync(file);
        harness.Encoder.Encoding = (_, _) =>
        {
            harness.Encoder.Failure = harness.Encoder.Started == 2 ? new IOException("The disk is gone.") : null;
            // The first one had an end without a word, and the failure was told of before the last one began.
            Assert.That(system.Shown, Has.Count.EqualTo(harness.Encoder.Started == 3 ? 1 : 0));
            return Task.CompletedTask;
        };
        harness.Panel.ExportAll();
        await harness.WaitUntilIdleAsync();

        Assert.That(system.Shown.Select(shown => (shown.Title, shown.Body)), Is.EqualTo(new[]
        {
            (ExportStrings.FailedTitle, "b.mp3 · The disk is gone."),
            ("1 of 3 exports failed", Path.GetFileNameWithoutExtension(harness.Scene.Uri!.LocalPath)),
        }));
        await system.ClickAsync(system.Shown[1]);
        Assert.That(harness.Panel.Page.Value, Is.EqualTo(ExportPage.Queue));

        await system.ClickAsync(system.Shown[0], onButton: true);
        Assert.That((harness.Panel.Page.Value, harness.Panel.FileName.Value), Is.EqualTo((ExportPage.Export, "b.mp3")), "its settings");
    }

    [AvaloniaTest]
    public async Task One_that_is_exported_again_meanwhile_counts_once_with_its_last_end()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("notice-again");
        using var system = new FakeSystem(harness);
        TaskCompletionSource second = HoldSecond(harness, new IOException("The disk is gone."));
        await harness.AddSoundAsync("a.mp3");
        await harness.AddSoundAsync("b.mp3");
        harness.Panel.ExportAll();
        await HeadlessTestHelpers.WaitUntilAsync(() => system.Shown.Count == 1, TestLimits.Hang, "The failure was not told of.");

        harness.Panel.PastJobs.Single(job => job.Title.Value == "a.mp3").Export();
        second.SetResult();
        await harness.WaitUntilIdleAsync();
        Assert.That(system.Shown.Select(shown => shown.Title), Is.EqualTo(new[] { ExportStrings.FailedTitle, "2 exports completed" }));
    }

    [AvaloniaTest]
    public async Task A_queue_whose_scene_has_closed_is_told_of_too()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("notice-closed");
        using var system = new FakeSystem(harness);
        string scene = Path.GetFileNameWithoutExtension(harness.Scene.Uri!.LocalPath);
        TaskCompletionSource second = HoldSecond(harness);
        await harness.AddSoundAsync("a.mp3");
        await harness.AddSoundAsync("b.mp3");
        harness.Panel.ExportAll();
        await HeadlessTestHelpers.WaitUntilAsync(() => harness.Encoder.Started == 2, TestLimits.Hang, "The second one did not begin.");

        await TestShell.Editor.CloseTabItem(TestShell.Editor.SelectedTabItem.Value!, saveChanges: true);
        second.SetResult();
        await HeadlessTestHelpers.WaitUntilAsync(() => system.Shown.Count > 0, TestLimits.Hang, "Nothing was told.");
        Assert.That(system.Shown.Select(shown => (shown.Title, shown.Body)), Is.EqualTo(new[] { ("2 exports completed", scene) }));

        // The window that it was in can have closed too.
        harness.Editor.EditorService.ShowInFront = null;
        await system.ClickAsync(system.Shown[0]);
        Assert.That(system.BroughtToFront, Is.EqualTo(1));
    }

    // The first export fails when there is a failure for it, and the second one waits for the result to be set.
    private static TaskCompletionSource HoldSecond(ExportPanelHarness harness, Exception? failure = null)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Encoder.Encoding = async (_, _) =>
        {
            harness.Encoder.Failure = harness.Encoder.Started == 1 ? failure : null;
            if (harness.Encoder.Started == 2) await release.Task;
        };
        return release;
    }

    [AvaloniaTest]
    public async Task Nothing_is_told_to_a_user_who_is_in_Beutl_who_turned_it_off_or_who_stopped_the_export()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("notice-none");
        using var system = new FakeSystem(harness) { IsInFront = true };
        await ExportAsync("front.mp3");

        system.IsInFront = false;
        system.Config.NotifiesExportEnd.Value = false;
        await ExportAsync("off.mp3");

        system.Config.NotifiesExportEnd.Value = true;
        await harness.OpenPanelAsync();
        await harness.NameSoundAsync("stopped.mp3");
        harness.Hold();
        harness.Panel.Export();
        await harness.WaitUntilHalfWayAsync();
        harness.Panel.StopAll();
        await harness.WaitUntilIdleAsync();
        Assert.That(system.Shown, Is.Empty);

        async Task ExportAsync(string file)
        {
            if (!harness.Panel.IsOpen.Value) await harness.OpenPanelAsync();
            await harness.NameSoundAsync(file);
            harness.Panel.Export();
            await harness.WaitUntilIdleAsync();
        }
    }

    [AvaloniaTest]
    public void The_icon_of_the_app_shows_the_mean_of_the_exports_of_every_window_until_they_have_ended()
    {
        var display = new FakeDisplay();
        var follower = new ExportProgressFollower(display);
        using var first = new BehaviorSubject<ImmutableArray<IRunningOutput>>([]);
        using var second = new BehaviorSubject<ImmutableArray<IRunningOutput>>([]);
        follower.Follow(first);
        IDisposable window = follower.Follow(second);
        var a = new FakeOutput(0.25);
        var b = new FakeOutput(0.75);

        Do(() => first.OnNext([a]));
        // One that no window started is in all of them.
        Do(() => second.OnNext([a]));
        Do(() => a.Progress.Value = new OutputProgress(OutputStage.Running, 0.251));
        Do(() => second.OnNext([a, b]));
        Do(window.Dispose);
        // One on another computer that is cut off is not at work any more, which is known on another thread.
        Do(() => Task.Run(() => first.OnNext([])).Wait());
        Do(() => a.Progress.Value = new OutputProgress(OutputStage.Running, 0.9));
        Assert.That(display.Shown, Is.EqualTo(new double?[] { 0.25, 0.5, 0.25, null }));

        static void Do(Action action)
        {
            action();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task The_settings_say_that_the_system_keeps_the_notifications_back_with_a_link_that_is_in_reach()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("notice-settings");
        using var system = new FakeSystem(harness) { IsTurnedOff = true };
        var page = new EditorSettingsPage();
        var window = new Window { Width = 480, Height = 800, Content = page };
        window.Show();
        // As the navigation does it.
        page.DataContext = new EditorSettingsPageViewModel(new GlobalConfiguration(), null, null, null, null, system.Notifier);
        HeadlessTestHelpers.Settle();

        HyperlinkButton link = page.GetVisualDescendants().OfType<HyperlinkButton>().Single(button => button.Content as string == SettingsStrings.OpenSystemSettings);
        var row = link.FindAncestorOfType<OptionsDisplayItem>()!;
        Assert.That(link.IsEffectivelyVisible, Is.True);
        Assert.That(
            link.TranslatePoint(new Point(link.Bounds.Width, 0), row)!.Value.X,
            Is.LessThanOrEqualTo(row.GetVisualDescendants().OfType<ToggleSwitch>().Single().TranslatePoint(default, row)!.Value.X));
        window.Close();
    }

    [Test]
    public void A_toast_of_Windows_has_what_the_notification_says_whatever_is_in_the_names()
    {
        XElement toast = XElement.Parse(WindowsNotifier.CreateXml(new SystemNotification("1", "Done", "a <b> & \"c\".mp4", "Open", Picture: Path.GetFullPath("a b.png"))));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(toast.Descendants("text").Select(text => text.Value), Is.EqualTo(new[] { "Done", "a <b> & \"c\".mp4" }));
            Assert.That(toast.Descendants("image").Single().Attribute("src")?.Value, Does.StartWith("file:///").And.EndsWith("a%20b.png"));
            Assert.That(toast.Descendants("action").Single().Attribute("content")?.Value, Is.EqualTo("Open"));
        }
    }

    private sealed class FakeDisplay : IExportProgressDisplay
    {
        public List<double?> Shown { get; } = [];

        public void Show(double ratio) => Add(ratio);

        public void Clear() => Add(null);

        private void Add(double? ratio)
        {
            Dispatcher.UIThread.VerifyAccess();
            Shown.Add(ratio);
        }
    }

    private sealed class FakeOutput(double ratio) : IRunningOutput
    {
        public ReactivePropertySlim<OutputProgress> Progress { get; } = new(new OutputProgress(OutputStage.Running, ratio));

        IReadOnlyReactiveProperty<OutputProgress> IRunningOutput.Progress => Progress;

        public string Name => "";

        public string Title => "";

        public string? DestinationFile => null;

        public bool IsByAgent => false;

        public Guid? AgentThreadId => null;

        public void Stop()
        {
        }

        public void StopWithItsQueue()
        {
        }
    }

    private sealed class FakeSystem : ISystemNotifier, IDisposable
    {
        public FakeSystem(ExportPanelHarness harness)
        {
            Notifier = new ExportNotifier(this, Config, () => IsInFront, () => BroughtToFront++);
            harness.Panel.Notifier = Notifier;
            harness.Editor.EditorService.ShowInFront = _ =>
            {
                BroughtToFront++;
                return Task.CompletedTask;
            };
        }

        public event Action<SystemNotificationClick>? Clicked;

        public ExportNotifier Notifier { get; }

        public EditorConfig Config { get; } = new();

        public bool IsTurnedOff { get; set; }

        public bool IsInFront { get; set; }

        public int Prepared { get; private set; }

        public int BroughtToFront { get; private set; }

        public List<SystemNotification> Shown { get; } = [];

        // As the system does, on a thread of its own.
        public async Task ClickAsync(SystemNotification notification, bool onButton = false)
        {
            await Task.Run(() => Clicked?.Invoke(new SystemNotificationClick(notification.Id, onButton)));
            HeadlessTestHelpers.Settle();
        }

        public Task PrepareAsync()
        {
            Prepared++;
            return Task.CompletedTask;
        }

        public Task<bool> IsTurnedOffAsync() => Task.FromResult(IsTurnedOff);

        public Task ShowAsync(SystemNotification notification)
        {
            Shown.Add(notification);
            return Task.CompletedTask;
        }

        public void OpenSettings()
        {
        }

        public void Dispose() => Notifier.Dispose();
    }
}
