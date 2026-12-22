using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Beutl.Collections;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.OutputTab;
using Beutl.Editor.Components.OutputTab.ViewModels;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Tools;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

// Export Checked Profiles exports the checked profiles of a scene one after another, under one output lease.
[TestFixture]
[NonParallelizable]
public sealed class OutputBatchRunTests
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
    public async Task Only_the_checked_profiles_run_in_the_order_the_picker_lists_them()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-order");
        // Pinned, it comes first although its name sorts last.
        Preferences.Default.Set(OutputPickerOrder.PinnedProfilesKey, "[\"zeta\"]");
        var started = new List<string>();
        using var service = new OutputService(editor);
        foreach (string name in new[] { "beta", "gamma", "alpha", "zeta" })
        {
            AddProfile(service, editor, new FakeOutputContext(name, started) { CompletesAtOnce = true }, name != "gamma");
        }

        using var notifications = new NotificationCapture(TestShell.Notifications);
        OutputBatchRun run = service.StartCheckedRun()!;
        await run.Completion.WaitAsync(s_timeout);

        Assert.Multiple(() =>
        {
            Assert.That(started, Is.EqualTo(new[] { "zeta", "alpha", "beta" }));
            Assert.That(run.Profiles.Select(profile => profile.Context.Name.Value),
                Is.EqualTo(new[] { "zeta", "alpha", "beta" }));
            Assert.That(run.ExportedCount, Is.EqualTo(3));
            Assert.That(service.CheckedRun.Value, Is.Null);
            Assert.That(Messages(notifications, NotificationType.Success),
                Is.EqualTo(new[] { Format(Strings.Output_ExportCheckedCompleted, 3, 3) }));
        });

        using var picker = new OutputPickerViewModel(service.Items, new CoreList<OutputPresetItem>());
        Assert.That(picker.ProfileItems.Select(item => item.DisplayName),
            Is.EqualTo(new[] { "zeta", "alpha", "beta", "gamma" }));
    }

    [AvaloniaTest]
    public async Task A_failed_profile_does_not_stop_the_run_and_is_counted_in_the_summary()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-failure");
        using var service = new OutputService(editor);
        // The context reports this failure itself, so the run must not show it again.
        var reported = new InvalidOperationException("reported by the context");
        OutputFailureReporting.MarkFailureAsReported(reported);
        var first = new FakeOutputContext("a") { CompletesAtOnce = true };
        var failing = new FakeOutputContext("b") { AsynchronousFailure = reported };
        var last = new FakeOutputContext("c") { CompletesAtOnce = true };
        foreach (FakeOutputContext context in new[] { first, failing, last })
        {
            AddProfile(service, editor, context, true);
        }

        using var notifications = new NotificationCapture(TestShell.Notifications);
        OutputBatchRun run = service.StartCheckedRun()!;
        await run.Completion.WaitAsync(s_timeout);

        Assert.Multiple(() =>
        {
            Assert.That(new[] { first.RunCount, failing.RunCount, last.RunCount }, Is.EqualTo(new[] { 1, 1, 1 }));
            Assert.That(run.ExportedCount, Is.EqualTo(2));
            Assert.That(run.FailedCount, Is.EqualTo(1));
            Assert.That(Messages(notifications, NotificationType.Error), Is.Empty);
            Assert.That(Messages(notifications, NotificationType.Warning),
                Is.EqualTo(new[] { Format(Strings.Output_ExportCheckedFailed, 2, 3, 1) }));
        });
        AssertWorkspaceMutationAvailable();
    }

    [AvaloniaTest]
    public async Task A_failure_the_context_did_not_report_is_shown_once()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-unreported");
        using var service = new OutputService(editor);
        var unreported = new InvalidOperationException("unreported failure");
        var failing = new FakeOutputContext("a") { AsynchronousFailure = unreported };
        var next = new FakeOutputContext("b") { CompletesAtOnce = true };
        AddProfile(service, editor, failing, true);
        AddProfile(service, editor, next, true);

        using var notifications = new NotificationCapture(TestShell.Notifications);
        OutputBatchRun run = service.StartCheckedRun()!;
        await run.Completion.WaitAsync(s_timeout);

        Assert.Multiple(() =>
        {
            Assert.That(Messages(notifications, NotificationType.Error), Is.EqualTo(new[] { unreported.Message }));
            Assert.That(OutputFailureReporting.WasFailureReported(unreported), Is.True);
            Assert.That(next.RunCount, Is.EqualTo(1));
            Assert.That(Messages(notifications, NotificationType.Warning),
                Is.EqualTo(new[] { Format(Strings.Output_ExportCheckedFailed, 1, 2, 1) }));
        });
    }

    // The Export button that started the profile and the run that joined it both wait for the same failure.
    [AvaloniaTest]
    public async Task A_failure_of_a_joined_profile_is_shown_once()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-joined-failure");
        using var service = new OutputService(editor);
        var failing = new FakeOutputContext("a");
        OutputProfileItem item = AddProfile(service, editor, failing, true);
        using var notifications = new NotificationCapture(TestShell.Notifications);
        Task encodeButton = AwaitLikeTheExportButton(StartOutput(item));

        OutputBatchRun run = service.StartCheckedRun()!;
        var unreported = new InvalidOperationException("unreported joined failure");
        failing.Fail(unreported);
        await Task.WhenAll(encodeButton, run.Completion).WaitAsync(s_timeout);

        Assert.Multiple(() =>
        {
            Assert.That(failing.RunCount, Is.EqualTo(1));
            Assert.That(Messages(notifications, NotificationType.Error), Is.EqualTo(new[] { unreported.Message }));
            Assert.That(run.FailedCount, Is.EqualTo(1));
        });
    }

    [AvaloniaTest]
    public async Task Stop_after_current_lets_the_current_profile_finish_and_starts_no_other()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-stop-after");
        using var service = new OutputService(editor);
        FakeOutputContext[] contexts = [new("a"), new("b"), new("c")];
        foreach (FakeOutputContext context in contexts)
        {
            AddProfile(service, editor, context, true);
        }

        using var notifications = new NotificationCapture(TestShell.Notifications);
        OutputBatchRun run = service.StartCheckedRun()!;
        try
        {
            await contexts[0].Started.WaitAsync(s_timeout);
            run.StopAfterCurrent();

            Assert.Multiple(() =>
            {
                Assert.That(run.IsStopRequested.Value, Is.True);
                Assert.That(contexts[0].CancellationRequested, Is.False);
                Assert.That(run.Completion.IsCompleted, Is.False);
            });

            contexts[0].Finish();
            await run.Completion.WaitAsync(s_timeout);

            Assert.Multiple(() =>
            {
                Assert.That(contexts.Select(context => context.RunCount), Is.EqualTo(new[] { 1, 0, 0 }));
                Assert.That(run.ExportedCount, Is.EqualTo(1));
                Assert.That(service.CheckedRun.Value, Is.Null);
                Assert.That(Messages(notifications, NotificationType.Information),
                    Is.EqualTo(new[] { Format(Strings.Output_ExportCheckedStopped, 1, 3) }));
            });
            AssertWorkspaceMutationAvailable();
        }
        finally
        {
            await EndAsync(run, contexts);
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Stop_now_cancels_the_current_profile_and_starts_no_other(bool throughTheProfile)
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-stop-now");
        using var service = new OutputService(editor);
        FakeOutputContext[] contexts = [new("a"), new("b")];
        OutputProfileItem current = AddProfile(service, editor, contexts[0], true);
        AddProfile(service, editor, contexts[1], true);

        using var notifications = new NotificationCapture(TestShell.Notifications);
        OutputBatchRun run = service.StartCheckedRun()!;
        try
        {
            await contexts[0].Started.WaitAsync(s_timeout);
            if (throughTheProfile)
                ((IRunningOutput)current).StopWithItsRun();
            else
                run.StopNow();
            await run.Completion.WaitAsync(s_timeout);

            Assert.Multiple(() =>
            {
                Assert.That(contexts[0].CancellationRequested, Is.True);
                Assert.That(current.IsRunning.Value, Is.False);
                Assert.That(contexts[1].RunCount, Is.Zero);
                Assert.That(run.CanceledCount, Is.EqualTo(1));
                Assert.That(current.BatchRun, Is.Null);
                Assert.That(Messages(notifications, NotificationType.Information),
                    Is.EqualTo(new[] { Format(Strings.Output_ExportCheckedStopped, 0, 2) }));
            });
            AssertWorkspaceMutationAvailable();
        }
        finally
        {
            await EndAsync(run, contexts);
        }
    }

    [AvaloniaTest]
    public async Task A_profile_canceled_on_its_own_is_skipped_and_the_run_goes_on()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-own-cancel");
        using var service = new OutputService(editor);
        FakeOutputContext[] contexts = [new("a"), new("b")];
        OutputProfileItem first = AddProfile(service, editor, contexts[0], true);
        AddProfile(service, editor, contexts[1], true);

        using var notifications = new NotificationCapture(TestShell.Notifications);
        OutputBatchRun run = service.StartCheckedRun()!;
        try
        {
            await contexts[0].Started.WaitAsync(s_timeout);
            first.Cancel();
            await contexts[1].Started.WaitAsync(s_timeout);

            Assert.That(run.IsStopRequested.Value, Is.False);

            contexts[1].Finish();
            await run.Completion.WaitAsync(s_timeout);

            Assert.Multiple(() =>
            {
                Assert.That(run.CanceledCount, Is.EqualTo(1));
                Assert.That(run.ExportedCount, Is.EqualTo(1));
                Assert.That(Messages(notifications, NotificationType.Information),
                    Is.EqualTo(new[] { Format(Strings.Output_ExportCheckedCompleted, 1, 2) }));
            });
        }
        finally
        {
            await EndAsync(run, contexts);
        }
    }

    [AvaloniaTest]
    public async Task A_busy_workspace_starts_nothing_and_warns_once()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-busy");
        using var service = new OutputService(editor);
        FakeOutputContext[] contexts = [new("a"), new("b")];
        foreach (FakeOutputContext context in contexts)
        {
            AddProfile(service, editor, context, true);
        }

        using var notifications = new NotificationCapture(TestShell.Notifications);
        OutputBatchRun? run;
        using (TestShell.Editor.ActiveWorkspace.Value.TryBeginWorktreeMutation()!)
        {
            run = service.StartCheckedRun();
        }

        Assert.Multiple(() =>
        {
            Assert.That(run, Is.Null);
            Assert.That(service.CheckedRun.Value, Is.Null);
            Assert.That(contexts.Select(context => context.RunCount), Is.EqualTo(new[] { 0, 0 }));
            Assert.That(notifications.All.Select(notification => (notification.Type, notification.Message)),
                Is.EqualTo(new[] { (NotificationType.Warning, Strings.Output_WorkspaceBusy) }));
        });
        AssertWorkspaceMutationAvailable();
    }

    [AvaloniaTest]
    public async Task A_profile_that_cannot_start_stops_the_run_with_its_own_warning()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-refused");
        using var service = new OutputService(editor);
        var refused = new FakeOutputContext("a");
        var next = new FakeOutputContext("b");
        service.Items.Add(new OutputProfileItem(refused, editor, new RefusingRunHost()) { IsChecked = { Value = true } });
        AddProfile(service, editor, next, true);

        using var notifications = new NotificationCapture(TestShell.Notifications);
        OutputBatchRun run = service.StartCheckedRun()!;
        await run.Completion.WaitAsync(s_timeout);

        Assert.Multiple(() =>
        {
            Assert.That(refused.RunCount, Is.Zero);
            Assert.That(next.RunCount, Is.Zero);
            Assert.That(Messages(notifications, NotificationType.Warning),
                Is.EqualTo(new[] { Strings.Output_WorkspaceBusy }));
            Assert.That(Messages(notifications, NotificationType.Information),
                Is.EqualTo(new[] { Format(Strings.Output_ExportCheckedStopped, 0, 2) }));
        });
        AssertWorkspaceMutationAvailable();
    }

    [AvaloniaTest]
    public async Task A_profile_already_exporting_is_joined_and_not_started_again()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-join");
        using var service = new OutputService(editor);
        FakeOutputContext[] contexts = [new("a"), new("b")];
        OutputProfileItem first = AddProfile(service, editor, contexts[0], true);
        AddProfile(service, editor, contexts[1], true);
        Task execution = StartOutput(first);
        await contexts[0].Started.WaitAsync(s_timeout);

        using var notifications = new NotificationCapture(TestShell.Notifications);
        OutputBatchRun run = service.StartCheckedRun()!;
        try
        {
            Assert.That(run.CurrentProfile.Value, Is.SameAs(first));
            contexts[0].Finish();
            await execution.WaitAsync(s_timeout);
            await contexts[1].Started.WaitAsync(s_timeout);
            contexts[1].Finish();
            await run.Completion.WaitAsync(s_timeout);

            Assert.Multiple(() =>
            {
                Assert.That(contexts.Select(context => context.RunCount), Is.EqualTo(new[] { 1, 1 }));
                Assert.That(Messages(notifications, NotificationType.Success),
                    Is.EqualTo(new[] { Format(Strings.Output_ExportCheckedCompleted, 2, 2) }));
            });
        }
        finally
        {
            await EndAsync(run, contexts);
        }
    }

    [AvaloniaTest]
    public async Task The_run_holds_the_workspace_between_profiles_and_releases_it_at_the_end()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-lease");
        using var service = new OutputService(editor);
        FakeOutputContext[] contexts = [new("a"), new("b")];
        AddProfile(service, editor, contexts[0], true);
        OutputProfileItem second = AddProfile(service, editor, contexts[1], true);

        OutputBatchRun run = service.StartCheckedRun()!;
        bool? mutationBlockedBetween = null;
        // The run names the next profile before starting it: the first has given back its own lease by then, and the
        // second has not taken one yet.
        using IDisposable probe = run.CurrentProfile.Subscribe(profile =>
        {
            if (ReferenceEquals(profile, second))
                mutationBlockedBetween = !CanBeginWorkspaceMutation();
        });
        try
        {
            await contexts[0].Started.WaitAsync(s_timeout);
            contexts[0].Finish();
            await contexts[1].Started.WaitAsync(s_timeout);

            Assert.That(mutationBlockedBetween, Is.True);

            contexts[1].Finish();
            await run.Completion.WaitAsync(s_timeout);
            AssertWorkspaceMutationAvailable();
        }
        finally
        {
            await EndAsync(run, contexts);
        }
    }

    // Closing the scene ends the run after the profile exporting now, which keeps running.
    [AvaloniaTest]
    public async Task Closing_the_scene_lets_the_current_profile_finish_and_then_releases_the_workspace()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-dispose");
        string profilePath = ProfilePath(editor);
        var tab = new OutputTabViewModel(editor);
        bool tabDisposed = false;
        FakeOutputContext[] contexts = [new("a", outputObject: editor.Scene), new("b", outputObject: editor.Scene)];
        OutputBatchRun? run = null;
        try
        {
            foreach (FakeOutputContext context in contexts)
            {
                var item = new OutputProfileItem(context, editor, TestShell.Editor.ActiveWorkspace.Value);
                tab.Items.Add(item);
                item.IsChecked.Value = true;
            }

            using var notifications = new NotificationCapture(TestShell.Notifications);
            run = tab.ExportCheckedProfiles()!;
            await contexts[0].Started.WaitAsync(s_timeout);
            string saved = File.ReadAllText(profilePath);

            EditorTabItem editorTab = TestShell.Editor.TabItems.Single(item => ReferenceEquals(item.Context.Value, editor));
            await TestShell.Editor.CloseTabItem(editorTab, saveChanges: false);
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(contexts[0].CancellationRequested, Is.False);
                Assert.That(run.Completion.IsCompleted, Is.False);
            });
            AssertWorkspaceMutationBlocked();

            contexts[0].Finish();
            await run.Completion.WaitAsync(s_timeout);

            Assert.Multiple(() =>
            {
                Assert.That(contexts.Select(context => context.RunCount), Is.EqualTo(new[] { 1, 0 }));
                Assert.That(run.ExportedCount, Is.EqualTo(1));
                Assert.That(File.ReadAllText(profilePath), Is.EqualTo(saved));
                Assert.That(Messages(notifications, NotificationType.Information),
                    Is.EqualTo(new[] { Format(Strings.Output_ExportCheckedStopped, 1, 2) }));
            });
            AssertWorkspaceMutationAvailable();
        }
        finally
        {
            if (!tabDisposed)
            {
                tab.Dispose();
                tabDisposed = true;
            }

            if (run != null)
            {
                await EndAsync(run, contexts);
            }
        }
    }

    // Closing the Output tab leaves the profiles and their run alive, as the scene editor owns them.
    [AvaloniaTest]
    public async Task Closing_the_output_tab_leaves_the_checked_run_running()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-tab-close");
        var tab = new OutputTabViewModel(editor);
        FakeOutputContext[] contexts = [new("a"), new("b")];
        foreach (FakeOutputContext context in contexts)
        {
            var item = new OutputProfileItem(context, editor, TestShell.Editor.ActiveWorkspace.Value);
            tab.Items.Add(item);
            item.IsChecked.Value = true;
        }

        OutputBatchRun? run = null;
        try
        {
            run = tab.ExportCheckedProfiles()!;
            await contexts[0].Started.WaitAsync(s_timeout);
            tab.Dispose();
            tab = null!;

            Assert.That(run.Completion.IsCompleted, Is.False);
            contexts[0].Finish();
            await contexts[1].Started.WaitAsync(s_timeout);
            contexts[1].Finish();
            await run.Completion.WaitAsync(s_timeout);

            Assert.Multiple(() =>
            {
                Assert.That(contexts.Select(context => context.RunCount), Is.EqualTo(new[] { 1, 1 }));
                Assert.That(run.ExportedCount, Is.EqualTo(2));
            });
        }
        finally
        {
            tab?.Dispose();
            if (run != null)
            {
                await EndAsync(run, contexts);
            }
        }
    }

    // A profile that fails before its first await ends the run inside the call that started it.
    [AvaloniaTest]
    public async Task A_run_that_ends_while_it_starts_leaves_no_run_behind()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-sync");
        using var tab = new OutputTabViewModel(editor);
        tab.AddItem(SceneOutputExtension.Instance);
        Assert.That(tab.Items, Has.Count.EqualTo(2));
        foreach (OutputProfileItem item in tab.Items)
        {
            // Neither has a destination file.
            item.IsChecked.Value = true;
        }

        using var notifications = new NotificationCapture(TestShell.Notifications);
        OutputBatchRun first = tab.ExportCheckedProfiles()!;

        Assert.Multiple(() =>
        {
            Assert.That(first.Completion.IsCompleted, Is.True);
            Assert.That(tab.CheckedRun.Value, Is.Null);
            Assert.That(first.FailedCount, Is.EqualTo(2));
        });

        OutputBatchRun second = tab.ExportCheckedProfiles()!;

        string[] missing = tab.Items
            .Select(item => Format(Strings.Output_DestinationMissing, item.Context.Name.Value))
            .ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(second, Is.Not.SameAs(first));
            Assert.That(second.Completion.IsCompleted, Is.True);
            Assert.That(tab.CheckedRun.Value, Is.Null);
            // Each profile reports its own failure once per run, and the run adds none.
            Assert.That(Messages(notifications, NotificationType.Error), Is.EqualTo(missing.Concat(missing)));
            Assert.That(Messages(notifications, NotificationType.Warning),
                Is.EqualTo(Enumerable.Repeat(Format(Strings.Output_ExportCheckedFailed, 0, 2, 2), 2)));
        });
        AssertWorkspaceMutationAvailable();
    }

    [AvaloniaTest]
    public async Task The_check_is_saved_only_when_set_and_is_restored()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-persist");
        string path = ProfilePath(editor);
        using (var tab = new OutputTabViewModel(editor))
        {
            tab.AddItem(SceneOutputExtension.Instance);
            tab.Save();
            tab.Items[1].IsChecked.Value = true;

            Assert.That(tab.CheckedCount.Value, Is.EqualTo(1));
        }

        // Saved by checking the profile, with the key between ObjectId and Context; the unchecked one has no key.
        JsonArray saved = JsonNode.Parse(File.ReadAllText(path))!.AsArray();
        Assert.Multiple(() =>
        {
            Assert.That(saved[0]!.AsObject().ContainsKey("Checked"), Is.False);
            Assert.That(saved[1]!.AsObject().Select(pair => pair.Key),
                Is.EqualTo(new[] { "Extension", "ObjectId", "Checked", "Context" }));
            Assert.That(saved[1]!["Checked"]!.GetValue<bool>(), Is.True);
        });

        // Another scene's checked profile in the same folder must come back as it was.
        var otherScene = new JsonObject
        {
            ["Extension"] = saved[1]!["Extension"]!.GetValue<string>(),
            ["ObjectId"] = Guid.NewGuid(),
            ["Checked"] = true,
            ["Context"] = new JsonObject { ["Name"] = "Other scene" }
        };
        saved.Add(otherScene.DeepClone());
        File.WriteAllText(path, saved.ToJsonString());

        using (var tab = new OutputTabViewModel(editor))
        {
            Assert.Multiple(() =>
            {
                Assert.That(tab.Items.Select(item => item.IsChecked.Value), Is.EqualTo(new[] { false, true }));
                Assert.That(tab.CheckedCount.Value, Is.EqualTo(1));
            });

            tab.Items[1].IsChecked.Value = false;

            Assert.That(tab.CheckedCount.Value, Is.Zero);
        }

        JsonArray resaved = JsonNode.Parse(File.ReadAllText(path))!.AsArray();
        Assert.Multiple(() =>
        {
            Assert.That(resaved, Has.Count.EqualTo(3));
            Assert.That(resaved.Take(2).Select(entry => entry!.AsObject().ContainsKey("Checked")),
                Is.EqualTo(new[] { false, false }));
            Assert.That(JsonNode.DeepEquals(resaved[2], otherScene), Is.True);
        });
    }

    [AvaloniaTest]
    public async Task The_checked_count_follows_checks_and_removals()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-count");
        using var service = new OutputService(editor);
        OutputProfileItem first = AddProfile(service, editor, new FakeOutputContext("a"), true);
        OutputProfileItem second = AddProfile(service, editor, new FakeOutputContext("b"), false);
        int changes = 0;
        using IDisposable counting = service.ChecksChanged.Subscribe(_ => changes++);

        Assert.That(service.CheckedCount.Value, Is.EqualTo(1));
        second.IsChecked.Value = true;
        Assert.That(service.CheckedCount.Value, Is.EqualTo(2));
        service.Items.Remove(first);
        first.Dispose();
        Assert.That(service.CheckedCount.Value, Is.EqualTo(1));
        // A removed profile no longer counts, and its check is no longer a change of this service.
        first.IsChecked.Value = false;

        Assert.Multiple(() =>
        {
            Assert.That(service.CheckedCount.Value, Is.EqualTo(1));
            Assert.That(changes, Is.EqualTo(1));
        });
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task A_profile_without_a_destination_or_an_encoder_names_what_is_missing(bool hasDestination)
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-missing");
        using var output = new OutputViewModel(editor);
        output.Name.Value = "Delivery";
        if (hasDestination)
        {
            output.DestinationFile.Value = Path.Combine(TestShell.NewWorkspace("batch-missing"), "out.mp4");
        }

        using var notifications = new NotificationCapture(TestShell.Notifications);
        Exception? failure = null;
        try
        {
            await output.RunAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        string expected = Format(
            hasDestination ? Strings.Output_EncoderMissing : Strings.Output_DestinationMissing, "Delivery");
        Assert.Multiple(() =>
        {
            Assert.That(failure, Is.TypeOf<InvalidOperationException>());
            Assert.That(failure!.Message, Is.EqualTo(expected));
            Assert.That(OutputFailureReporting.WasFailureReported(failure), Is.True);
            Assert.That(output.ProgressText.Value, Is.EqualTo(expected));
            Assert.That(Messages(notifications, NotificationType.Error), Is.EqualTo(new[] { expected }));
        });
    }

    private static OutputProfileItem AddProfile(
        OutputService service, EditViewModel editor, FakeOutputContext context, bool isChecked)
    {
        var item = new OutputProfileItem(context, editor, TestShell.Editor.ActiveWorkspace.Value);
        item.IsChecked.Value = isChecked;
        service.Items.Add(item);
        return item;
    }

    private static Task StartOutput(OutputProfileItem item)
    {
        Assert.That(item.TryStart(out Task? execution), Is.True);
        return execution!;
    }

    // What the Export button does with the export it started.
    private static async Task AwaitLikeTheExportButton(Task execution)
    {
        try
        {
            await execution;
        }
        catch (OperationCanceledException) when (execution.IsCanceled)
        {
        }
        catch (Exception ex)
        {
            await OutputFailureReporting.ReportUnreportedFailureAsync(ex, TestShell.Notifications);
        }
    }

    // Lets every profile end and waits for the run, so that a failed assertion leaves no export behind.
    private static async Task EndAsync(OutputBatchRun run, IEnumerable<FakeOutputContext> contexts)
    {
        run.StopNow();
        foreach (FakeOutputContext context in contexts)
        {
            context.Finish();
        }

        await run.Completion.WaitAsync(s_timeout);
    }

    private static string ProfilePath(EditViewModel editor)
        => Path.Combine(TestShell.ProjectRoot(editor), EditorConstants.BeutlFolder, "output-profile.json");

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

    private sealed class TestCoreObject : CoreObject;

    private sealed class FakeOutputContext(
        string name, List<string>? started = null, CoreObject? outputObject = null) : IOutputContext
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CancellationToken _cancellationToken;

        public OutputExtension Extension => SceneOutputExtension.Instance;

        public CoreObject Object { get; } = outputObject ?? new TestCoreObject
        {
            Uri = new Uri(Path.Combine(BeutlHomeIsolation.CurrentHome!, $"{name}.scene"))
        };

        public IReactiveProperty<string> Name { get; } = new ReactivePropertySlim<string>(name);

        public int RunCount { get; private set; }

        public Task Started => _started.Task;

        public bool CancellationRequested => _cancellationToken.IsCancellationRequested;

        public bool CompletesAtOnce { get; init; }

        public Exception? AsynchronousFailure { get; init; }

        public void Finish() => _finish.TrySetResult();

        public void Fail(Exception failure) => _finish.TrySetException(failure);

        public Task RunAsync(CancellationToken cancellationToken)
        {
            RunCount++;
            _cancellationToken = cancellationToken;
            started?.Add(name);
            _started.TrySetResult();
            if (CompletesAtOnce)
            {
                return Task.CompletedTask;
            }

            if (AsynchronousFailure is not null)
            {
                return Task.FromException(AsynchronousFailure);
            }

            return _finish.Task.WaitAsync(cancellationToken);
        }

        public void Dispose()
        {
        }

        public void WriteToJson(JsonObject json)
        {
        }

        public void ReadFromJson(JsonObject json)
        {
        }
    }

    // A workspace that admits no output, which the run's own lease rules out in practice.
    private sealed class RefusingRunHost : IOutputRunHost
    {
        public IDisposable? TryBeginOutputOperation() => null;

        public IDisposable TrackRunningOutput(OutputProfileItem item) => System.Reactive.Disposables.Disposable.Empty;

        public IRunningOutput? FindRunningOutputWriting(string destination) => null;
    }
}
