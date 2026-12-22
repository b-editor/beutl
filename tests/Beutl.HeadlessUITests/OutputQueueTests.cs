using System.Globalization;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Beutl.Configuration;
using Beutl.Editor.Components.OutputTab;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views.Tools;

namespace Beutl.HeadlessUITests;

// The app-level run and panel: every open scene's checked profiles, grouped by scene, run one at a time in tab order.
[TestFixture]
[NonParallelizable]
public sealed class OutputQueueTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(5);
    private string? _pinnedProfiles;

    [SetUp]
    public void ClearPinnedProfiles()
    {
        _pinnedProfiles = Preferences.Default.Get(OutputPickerOrder.PinnedProfilesKey, "[]");
        Preferences.Default.Set(OutputPickerOrder.PinnedProfilesKey, "[]");
    }

    [TearDown]
    public void RestorePinnedProfiles()
    {
        Preferences.Default.Set(OutputPickerOrder.PinnedProfilesKey, _pinnedProfiles ?? "[]");
    }

    [AvaloniaTest]
    public async Task Every_open_scenes_checked_profiles_run_in_tab_order_and_picker_order()
    {
        await TestReset.ResetShellAsync();
        (Project project, _, EditViewModel firstEditor) =
            await TestShell.OpenNewSceneAsync("queue-order", 320, 180, reset: false);
        (_, EditViewModel secondEditor) =
            await OutputQueueTestHelpers.AddSceneEditorAsync(project, firstEditor, "second");
        Preferences.Default.Set(OutputPickerOrder.PinnedProfilesKey, "[\"zeta\"]");
        var started = new List<string>();
        foreach ((string name, bool isChecked) in new[]
                 {
                     ("beta", true), ("zeta", true), ("gamma", false), ("alpha", true)
                 })
        {
            OutputQueueTestHelpers.AddProfile(firstEditor.OutputService, firstEditor,
                new QueueFakeOutputContext(name, started) { CompletesAtOnce = true }, isChecked);
        }

        foreach (string name in new[] { "m3", "k3", "l3" })
        {
            OutputQueueTestHelpers.AddProfile(secondEditor.OutputService, secondEditor,
                new QueueFakeOutputContext(name, started) { CompletesAtOnce = true }, true);
        }

        OutputBatchRun run = TestShell.Editor.OutputQueue.Start(TestShell.Notifications)!;
        await run.Completion.WaitAsync(s_timeout);

        Assert.Multiple(() =>
        {
            Assert.That(started, Is.EqualTo(new[] { "zeta", "alpha", "beta", "k3", "l3", "m3" }));
            Assert.That(run.Profiles.Select(profile => profile.Context.Name.Value),
                Is.EqualTo(new[] { "zeta", "alpha", "beta", "k3", "l3", "m3" }));
            Assert.That(run.ExportedCount, Is.EqualTo(6));
        });
        AssertWorkspaceMutationAvailable();
    }

    [AvaloniaTest]
    public async Task A_scene_closed_during_the_run_drops_out_and_its_later_profiles_do_not_start()
    {
        await TestReset.ResetShellAsync();
        (Project project, _, EditViewModel firstEditor) =
            await TestShell.OpenNewSceneAsync("queue-close", 320, 180, reset: false);
        (_, EditViewModel secondEditor) =
            await OutputQueueTestHelpers.AddSceneEditorAsync(project, firstEditor, "second");
        var firstRunning = new QueueFakeOutputContext("first-running");
        var firstWaiting = new QueueFakeOutputContext("first-waiting");
        var secondNext = new QueueFakeOutputContext("second-next") { CompletesAtOnce = true };
        OutputQueueTestHelpers.AddProfile(firstEditor.OutputService, firstEditor, firstRunning, true);
        OutputQueueTestHelpers.AddProfile(firstEditor.OutputService, firstEditor, firstWaiting, true);
        OutputQueueTestHelpers.AddProfile(secondEditor.OutputService, secondEditor, secondNext, true);
        using var panel = new OutputQueueViewModel(TestShell.Editor);
        using var notifications = new NotificationCapture(TestShell.Notifications);
        OutputBatchRun? run = null;
        try
        {
            run = panel.StartAllChecked()!;
            await firstRunning.Started.WaitAsync(s_timeout);
            Assert.Multiple(() =>
            {
                Assert.That(panel.Scenes, Has.Count.EqualTo(2));
                Assert.That(panel.Scenes[0].Editor, Is.SameAs(firstEditor));
            });

            EditorTabItem firstTab = TestShell.Editor.TabItems
                .Single(item => ReferenceEquals(item.Context.Value, firstEditor));
            await TestShell.Editor.CloseTabItem(firstTab, saveChanges: false);
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(panel.Scenes, Has.Count.EqualTo(1));
                Assert.That(panel.Scenes[0].Editor, Is.SameAs(secondEditor));
                Assert.That(firstRunning.CancellationRequested, Is.False);
                Assert.That(run.Completion.IsCompleted, Is.False);
                Assert.That(panel.IsRunning.Value, Is.True);
            });

            firstRunning.Finish();
            await run.Completion.WaitAsync(s_timeout);

            Assert.Multiple(() =>
            {
                Assert.That(firstRunning.RunCount, Is.EqualTo(1));
                Assert.That(firstWaiting.RunCount, Is.Zero);
                Assert.That(secondNext.RunCount, Is.EqualTo(1));
                Assert.That(run.ExportedCount, Is.EqualTo(2));
            });
            AssertWorkspaceMutationAvailable();
        }
        finally
        {
            await EndAsync(run, [firstRunning, firstWaiting, secondNext]);
        }
    }

    [AvaloniaTest]
    public async Task Stop_after_current_lets_the_current_profile_finish_and_starts_no_other()
    {
        await TestReset.ResetShellAsync();
        (Project project, _, EditViewModel firstEditor) =
            await TestShell.OpenNewSceneAsync("queue-stop-after", 320, 180, reset: false);
        (_, EditViewModel secondEditor) =
            await OutputQueueTestHelpers.AddSceneEditorAsync(project, firstEditor, "second");
        var first = new QueueFakeOutputContext("first");
        var second = new QueueFakeOutputContext("second");
        OutputQueueTestHelpers.AddProfile(firstEditor.OutputService, firstEditor, first, true);
        OutputQueueTestHelpers.AddProfile(secondEditor.OutputService, secondEditor, second, true);
        using var panel = new OutputQueueViewModel(TestShell.Editor);
        using var notificationsAfter = new NotificationCapture(TestShell.Notifications);
        OutputBatchRun? afterRun = null;
        try
        {
            afterRun = panel.StartAllChecked()!;
            await first.Started.WaitAsync(s_timeout);

            Assert.Multiple(() =>
            {
                Assert.That(panel.IsRunning.Value, Is.True);
                Assert.That(panel.CanStart.Value, Is.False);
                Assert.That(panel.CanStop.Value, Is.True);
                Assert.That(panel.CanStopAfterCurrent.Value, Is.True);
                Assert.That(panel.Progress.Value, Is.EqualTo("1/2"));
                Assert.That(panel.Status.Value,
                    Is.EqualTo(Format(Strings.Output_ExportingProfile, 1, 2, "first")));
                Assert.That(panel.Run.Value, Is.SameAs(afterRun));
            });
            AssertWorkspaceMutationBlocked();
            Assert.That(TestShell.Editor.OutputQueue.Start(TestShell.Notifications), Is.SameAs(afterRun),
                "A second app-level run must not start while one is going.");

            panel.StopAfterCurrent();
            Assert.Multiple(() =>
            {
                Assert.That(afterRun.IsStopRequested.Value, Is.True);
                Assert.That(panel.CanStopAfterCurrent.Value, Is.False);
                Assert.That(first.CancellationRequested, Is.False);
            });

            first.Finish();
            await afterRun.Completion.WaitAsync(s_timeout);

            Assert.Multiple(() =>
            {
                Assert.That(first.RunCount, Is.EqualTo(1));
                Assert.That(second.RunCount, Is.Zero);
                Assert.That(afterRun.ExportedCount, Is.EqualTo(1));
                Assert.That(panel.IsRunning.Value, Is.False);
                Assert.That(panel.CanStart.Value, Is.True);
                Assert.That(panel.Status.Value, Is.Null);
                Assert.That(panel.Progress.Value, Is.Null);
                Assert.That(Messages(notificationsAfter, NotificationType.Information),
                    Is.EqualTo(new[] { Format(Strings.Output_ExportCheckedStopped, 1, 2) }));
            });
            AssertWorkspaceMutationAvailable();
        }
        finally
        {
            await EndAsync(afterRun, [first, second]);
        }
    }

    [AvaloniaTest]
    public async Task Stop_now_cancels_the_current_profile_and_starts_no_other()
    {
        await TestReset.ResetShellAsync();
        (Project project, _, EditViewModel firstEditor) =
            await TestShell.OpenNewSceneAsync("queue-stop-now", 320, 180, reset: false);
        (_, EditViewModel secondEditor) =
            await OutputQueueTestHelpers.AddSceneEditorAsync(project, firstEditor, "second");
        var first = new QueueFakeOutputContext("first");
        var second = new QueueFakeOutputContext("second");
        OutputQueueTestHelpers.AddProfile(firstEditor.OutputService, firstEditor, first, true);
        OutputQueueTestHelpers.AddProfile(secondEditor.OutputService, secondEditor, second, true);
        using var panel = new OutputQueueViewModel(TestShell.Editor);
        using var notifications = new NotificationCapture(TestShell.Notifications);
        OutputBatchRun? run = null;
        try
        {
            run = panel.StartAllChecked()!;
            await first.Started.WaitAsync(s_timeout);
            panel.StopNow();
            await run.Completion.WaitAsync(s_timeout);

            Assert.Multiple(() =>
            {
                Assert.That(first.CancellationRequested, Is.True);
                Assert.That(first.RunCount, Is.EqualTo(1));
                Assert.That(second.RunCount, Is.Zero);
                Assert.That(run.CanceledCount, Is.EqualTo(1));
                Assert.That(panel.IsRunning.Value, Is.False);
                Assert.That(panel.CanStart.Value, Is.True);
                Assert.That(Messages(notifications, NotificationType.Information),
                    Is.EqualTo(new[] { Format(Strings.Output_ExportCheckedStopped, 0, 2) }));
            });
            AssertWorkspaceMutationAvailable();
        }
        finally
        {
            await EndAsync(run, [first, second]);
        }
    }

    [AvaloniaTest]
    public async Task Panel_lists_grouped_checked_profiles_updates_live_and_starts_the_run()
    {
        await TestReset.ResetShellAsync();
        (Project project, _, EditViewModel firstEditor) =
            await TestShell.OpenNewSceneAsync("queue-panel", 320, 180, reset: false);
        using var panel = new OutputQueueViewModel(TestShell.Editor);
        Assert.Multiple(() =>
        {
            Assert.That(panel.Scenes, Has.Count.EqualTo(1));
            Assert.That(panel.Scenes[0].Editor, Is.SameAs(firstEditor));
            Assert.That(panel.CheckedCount.Value, Is.Zero);
            Assert.That(panel.CanStart.Value, Is.False);
        });

        (Scene secondScene, EditViewModel secondEditor) =
            await OutputQueueTestHelpers.AddSceneEditorAsync(project, firstEditor, "second");
        Assert.That(panel.Scenes, Has.Count.EqualTo(2));
        Assert.That(panel.Scenes[1].Editor, Is.SameAs(secondEditor));

        EditorTabItem secondTab = TestShell.Editor.TabItems
            .Single(item => ReferenceEquals(item.Context.Value, secondEditor));
        await TestShell.Editor.CloseTabItem(secondTab, saveChanges: false);
        HeadlessTestHelpers.Settle();
        Assert.That(panel.Scenes, Has.Count.EqualTo(1));

        TestShell.Editor.ActivateTabItem(secondScene);
        HeadlessTestHelpers.Settle();
        secondEditor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
        Assert.Multiple(() =>
        {
            Assert.That(panel.Scenes, Has.Count.EqualTo(2));
            Assert.That(panel.Scenes[1].Editor, Is.SameAs(secondEditor));
        });

        var firstContext = new QueueFakeOutputContext("alpha");
        var secondContext = new QueueFakeOutputContext("gamma");
        OutputProfileItem firstProfile =
            OutputQueueTestHelpers.AddProfile(firstEditor.OutputService, firstEditor, firstContext, true);
        OutputProfileItem hiddenProfile =
            OutputQueueTestHelpers.AddProfile(firstEditor.OutputService, firstEditor,
                new QueueFakeOutputContext("beta"), false);
        OutputQueueTestHelpers.AddProfile(secondEditor.OutputService, secondEditor, secondContext, true);

        Assert.Multiple(() =>
        {
            Assert.That(panel.Scenes[0].Profiles.Select(profile => profile.Name), Is.EqualTo(new[] { "alpha" }));
            Assert.That(panel.Scenes[1].Profiles.Select(profile => profile.Name), Is.EqualTo(new[] { "gamma" }));
            Assert.That(panel.CheckedCount.Value, Is.EqualTo(2));
            Assert.That(panel.CanStart.Value, Is.True);
        });

        hiddenProfile.IsChecked.Value = true;
        Assert.Multiple(() =>
        {
            Assert.That(panel.Scenes[0].Profiles.Select(profile => profile.Name),
                Is.EqualTo(new[] { "alpha", "beta" }));
            Assert.That(panel.CheckedCount.Value, Is.EqualTo(3));
        });

        hiddenProfile.IsChecked.Value = false;
        OutputProfileItem added = OutputQueueTestHelpers.AddProfile(
            secondEditor.OutputService, secondEditor, new QueueFakeOutputContext("delta"), true);
        Assert.Multiple(() =>
        {
            Assert.That(panel.Scenes[0].Profiles.Select(profile => profile.Name), Is.EqualTo(new[] { "alpha" }));
            Assert.That(panel.Scenes[1].Profiles.Select(profile => profile.Name),
                Is.EqualTo(new[] { "delta", "gamma" }));
            Assert.That(panel.CheckedCount.Value, Is.EqualTo(3));
        });

        secondEditor.OutputService.Items.Remove(added);
        added.Dispose();
        Assert.Multiple(() =>
        {
            Assert.That(panel.Scenes[1].Profiles.Select(profile => profile.Name), Is.EqualTo(new[] { "gamma" }));
            Assert.That(panel.CheckedCount.Value, Is.EqualTo(2));
        });

        var view = new OutputQueueView { DataContext = panel };
        var window = new Window { Content = view, Width = 420, Height = 560 };
        OutputBatchRun? run = null;
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Button start = view.FindControl<Button>("StartButton")!;
            Assert.That(start.IsEffectivelyEnabled, Is.True);
            start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            run = panel.Run.Value!;
            await firstContext.Started.WaitAsync(s_timeout);
            HeadlessTestHelpers.Render();

            Assert.Multiple(() =>
            {
                Assert.That(panel.Run.Value, Is.SameAs(run));
                Assert.That(firstContext.RunCount, Is.EqualTo(1));
                Assert.That(secondContext.RunCount, Is.Zero);
                Assert.That(start.IsEffectivelyEnabled, Is.False);
                Assert.That(view.FindControl<Button>("StopButton")!.IsEffectivelyVisible, Is.True);
                Assert.That(view.FindControl<Button>("StopAfterCurrentButton")!.IsEffectivelyVisible, Is.True);
                Assert.That(panel.StartAllChecked(), Is.SameAs(run));
            });
            AssertWorkspaceMutationBlocked();

            firstContext.Finish();
            await secondContext.Started.WaitAsync(s_timeout);
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(panel.Progress.Value, Is.EqualTo("2/2"));
                Assert.That(panel.Status.Value,
                    Is.EqualTo(Format(Strings.Output_ExportingProfile, 2, 2, "gamma")));
            });
            secondContext.Finish();
            await run.Completion.WaitAsync(s_timeout);
            HeadlessTestHelpers.Render();

            Assert.Multiple(() =>
            {
                Assert.That(firstContext.RunCount, Is.EqualTo(1));
                Assert.That(secondContext.RunCount, Is.EqualTo(1));
                Assert.That(panel.Run.Value, Is.Null);
                Assert.That(panel.IsRunning.Value, Is.False);
                Assert.That(start.IsEffectivelyEnabled, Is.True);
            });
            AssertWorkspaceMutationAvailable();
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
            firstProfile.Dispose();
            hiddenProfile.Dispose();
            await EndAsync(run, [firstContext, secondContext]);
        }
    }

    [AvaloniaTest]
    public async Task A_busy_workspace_refuses_the_app_level_run_and_warns_once()
    {
        await TestReset.ResetShellAsync();
        (_, _, EditViewModel editor) =
            await TestShell.OpenNewSceneAsync("queue-busy", 320, 180, reset: false);
        var context = new QueueFakeOutputContext("busy") { CompletesAtOnce = true };
        OutputQueueTestHelpers.AddProfile(editor.OutputService, editor, context, true);
        using var panel = new OutputQueueViewModel(TestShell.Editor);
        using var notifications = new NotificationCapture(TestShell.Notifications);
        OutputBatchRun? run;
        using (TestShell.Editor.ActiveWorkspace.Value.TryBeginWorktreeMutation()!)
        {
            run = panel.StartAllChecked();
        }

        Assert.Multiple(() =>
        {
            Assert.That(run, Is.Null);
            Assert.That(panel.Run.Value, Is.Null);
            Assert.That(context.RunCount, Is.Zero);
            Assert.That(panel.Scenes[0].Profiles, Has.Count.EqualTo(1));
            Assert.That(panel.CheckedCount.Value, Is.EqualTo(1));
            Assert.That(panel.CanStart.Value, Is.True);
            Assert.That(notifications.All.Select(notification => (notification.Type, notification.Message)),
                Is.EqualTo(new[] { (NotificationType.Warning, Strings.Output_WorkspaceBusy) }));
        });
        AssertWorkspaceMutationAvailable();

        OutputBatchRun retried = panel.StartAllChecked()!;
        await retried.Completion.WaitAsync(s_timeout);
        Assert.Multiple(() =>
        {
            Assert.That(context.RunCount, Is.EqualTo(1));
            Assert.That(retried.ExportedCount, Is.EqualTo(1));
            Assert.That(panel.Run.Value, Is.Null);
            Assert.That(panel.CheckedCount.Value, Is.EqualTo(1));
        });
        AssertWorkspaceMutationAvailable();
    }

    [AvaloniaTest]
    public async Task A_scene_batch_and_the_app_queue_do_not_overlap_or_advance_after_stop()
    {
        await TestReset.ResetShellAsync();
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("queue-overlap", 320, 180, reset: false);
        var context = new QueueFakeOutputContext("scene-batch");
        OutputProfileItem profile = OutputQueueTestHelpers.AddProfile(editor.OutputService, editor, context, true);
        using var panel = new OutputQueueViewModel(TestShell.Editor);
        using var notifications = new NotificationCapture(TestShell.Notifications);
        OutputBatchRun sceneRun = editor.OutputService.StartCheckedRun()!;
        try
        {
            Assert.That(editor.OutputService.CheckedRun.Value, Is.SameAs(sceneRun));
            Assert.That(panel.StartAllChecked(), Is.Null,
                "The app-level queue must not start a second batch while a scene batch is running.");
            Assert.That(Messages(notifications, NotificationType.Warning),
                Is.EqualTo(new[] { Strings.Output_WorkspaceBusy }));
        }
        finally
        {
            await EndAsync(sceneRun, [context]);
        }

        var appContext = new QueueFakeOutputContext("app-pending");
        OutputProfileItem appProfile = OutputQueueTestHelpers.AddProfile(
            editor.OutputService, editor, appContext, true);
        OutputBatchRun appRun = panel.StartAllChecked()!;
        try
        {
            await appContext.Started.WaitAsync(s_timeout);
            Assert.That(editor.OutputService.StartCheckedRun(), Is.SameAs(appRun),
                "Starting the scene's checked profiles while the app queue runs shares the active queue run.");
            appContext.Finish();
            await appRun.Completion.WaitAsync(s_timeout);
        }
        finally
        {
            await EndAsync(appRun, [context, appContext]);
            appProfile.Dispose();
            profile.Dispose();
        }
    }

    [AvaloniaTest]
    public async Task Pin_changes_refresh_the_queue_panel_order()
    {
        await TestReset.ResetShellAsync();
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("queue-pin", 320, 180, reset: false);
        OutputProfileItem alpha = OutputQueueTestHelpers.AddProfile(
            editor.OutputService, editor, new QueueFakeOutputContext("alpha") { CompletesAtOnce = true }, true);
        OutputProfileItem beta = OutputQueueTestHelpers.AddProfile(
            editor.OutputService, editor, new QueueFakeOutputContext("beta") { CompletesAtOnce = true }, true);
        using var panel = new OutputQueueViewModel(TestShell.Editor);
        try
        {
            Assert.That(panel.Scenes[0].Profiles.Select(profile => profile.Name),
                Is.EqualTo(new[] { "alpha", "beta" }));

            Preferences.Default.Set(OutputPickerOrder.PinnedProfilesKey, "[\"beta\"]");
            OutputPickerOrder.NotifyPinnedProfilesChanged();

            Assert.That(panel.Scenes[0].Profiles.Select(profile => profile.Name),
                Is.EqualTo(new[] { "beta", "alpha" }),
                "The displayed order follows a pin change so it matches the order Start runs.");
        }
        finally
        {
            alpha.Dispose();
            beta.Dispose();
        }
    }

    [AvaloniaTest]
    public async Task The_tool_window_extension_opens_the_queue_panel()
    {
        await TestReset.ResetShellAsync();
        Assert.That(TestShell.MainViewModel.ToolWindowExtensions, Does.Contain(OutputQueueExtension.Instance));
        Assert.That(OutputQueueExtension.Instance.TryCreateContext(out IToolWindowContext? context), Is.True);
        using (context)
        {
            Assert.Multiple(() =>
            {
                Assert.That(context, Is.InstanceOf<OutputQueueViewModel>());
                Assert.That(context.Header, Is.EqualTo(Strings.OutputQueue));
                Assert.That(context.Extension, Is.SameAs(OutputQueueExtension.Instance));
            });
        }
    }

    private static async Task EndAsync(OutputBatchRun? run, IEnumerable<QueueFakeOutputContext> contexts)
    {
        run?.StopNow();
        foreach (QueueFakeOutputContext context in contexts)
        {
            context.Finish();
        }

        if (run != null)
        {
            await run.Completion.WaitAsync(s_timeout);
        }
    }

    private static string Format(string format, params object[] args)
        => string.Format(CultureInfo.CurrentCulture, format, args);

    private static IEnumerable<string> Messages(NotificationCapture notifications, NotificationType type)
        => notifications.All.Where(notification => notification.Type == type)
            .Select(notification => notification.Message)
            .ToArray();

    private static bool CanBeginWorkspaceMutation()
    {
        using IDisposable? operation = TestShell.Editor.ActiveWorkspace.Value.TryBeginWorktreeMutation();
        return operation is not null;
    }

    private static void AssertWorkspaceMutationBlocked()
    {
        Assert.That(CanBeginWorkspaceMutation(), Is.False);
    }

    private static void AssertWorkspaceMutationAvailable()
    {
        Assert.That(CanBeginWorkspaceMutation(), Is.True);
    }
}
