using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Beutl.Editor;
using Beutl.Editor.Components.OutputTab;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Tools;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

// The queue exports the outputs of a scene one after another, under one output lease.
[TestFixture]
[NonParallelizable]
public sealed class OutputQueueTests
{
    private static readonly TimeSpan s_timeout = TestLimits.Hang;

    [AvaloniaTest]
    public async Task Outputs_run_in_the_order_they_were_asked_for()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("queue-order");
        var started = new List<string>();
        FakeOutputContext[] contexts = [new("c", started), new("a", started), new("b", started)];
        OutputProfileItem[] items = [.. contexts.Select(context => CreateItem(editor, context))];
        OutputQueue queue = CreateQueue();
        var ended = new List<OutputProfileItem>();
        queue.Ended += ended.Add;

        queue.Add([items[0], items[1]]);
        try
        {
            // Asked for while the queue runs. The running one and a waiting one are not queued twice.
            queue.Add([items[2], items[0], items[1]]);
            Assert.Multiple(() =>
            {
                Assert.That(queue.Running, Is.EqualTo(new[] { items[0] }));
                Assert.That(queue.Waiting, Is.EqualTo(new[] { items[1], items[2] }));
            });

            foreach (FakeOutputContext context in contexts) context.Finish();
            await WaitForIdleAsync(queue);

            Assert.Multiple(() =>
            {
                Assert.That(started, Is.EqualTo(new[] { "c", "a", "b" }));
                Assert.That(ended, Is.EqualTo(items));
                Assert.That(queue.Waiting, Is.Empty);
            });
        }
        finally
        {
            await EndAsync(queue, contexts);
        }
    }

    [AvaloniaTest]
    public async Task A_failed_output_does_not_stop_the_queue()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("queue-failure");
        // The context reports this failure itself, so the queue must not show it again.
        var reported = new InvalidOperationException("reported by the context");
        OutputFailureReporting.MarkFailureAsReported(reported);
        var first = new FakeOutputContext("a") { CompletesAtOnce = true };
        var failing = new FakeOutputContext("b") { AsynchronousFailure = reported };
        var last = new FakeOutputContext("c") { CompletesAtOnce = true };
        OutputProfileItem[] items = [.. new[] { first, failing, last }.Select(context => CreateItem(editor, context))];
        OutputQueue queue = CreateQueue();

        using var notifications = new NotificationCapture(TestShell.Notifications);
        queue.Add(items);
        await WaitForIdleAsync(queue);

        Assert.Multiple(() =>
        {
            Assert.That(new[] { first.RunCount, failing.RunCount, last.RunCount }, Is.EqualTo(new[] { 1, 1, 1 }));
            Assert.That(items.Select(item => item.Result?.End),
                Is.EqualTo(new OutputEnd?[] { OutputEnd.Finished, OutputEnd.Failed, OutputEnd.Finished }));
            Assert.That(notifications.All, Is.Empty);
        });
        AssertWorkspaceMutationAvailable();
    }

    // As when an extension cannot write the settings of its output, and the list is not saved.
    [AvaloniaTest]
    public async Task What_follows_an_output_does_not_stop_the_queue()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("queue-follow-up");
        FakeOutputContext[] contexts = [new("a") { CompletesAtOnce = true }, new("b") { CompletesAtOnce = true }];
        OutputProfileItem[] items = [.. contexts.Select(context => CreateItem(editor, context))];
        OutputQueue queue = CreateQueue();
        queue.Ended += _ => throw new InvalidOperationException("The list was not saved.");

        queue.Add([items[0]]);
        await queue.AddAndWaitAsync(items[1]).WaitAsync(s_timeout);
        await WaitForIdleAsync(queue);

        Assert.That(contexts.Select(context => context.RunCount), Is.EqualTo(new[] { 1, 1 }));
        AssertWorkspaceMutationAvailable();
    }

    [AvaloniaTest]
    public async Task A_failure_the_context_did_not_report_is_shown_once()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("queue-unreported");
        var unreported = new InvalidOperationException("unreported failure");
        var failing = new FakeOutputContext("a") { AsynchronousFailure = unreported };
        var next = new FakeOutputContext("b") { CompletesAtOnce = true };
        OutputQueue queue = CreateQueue();

        using var notifications = new NotificationCapture(TestShell.Notifications);
        queue.Add([CreateItem(editor, failing), CreateItem(editor, next)]);
        await WaitForIdleAsync(queue);

        Assert.Multiple(() =>
        {
            Assert.That(Messages(notifications, NotificationType.Error), Is.EqualTo(new[] { unreported.Message }));
            Assert.That(OutputFailureReporting.WasFailureReported(unreported), Is.True);
            Assert.That(next.RunCount, Is.EqualTo(1));
        });
    }

    // The control of the output that asked for it and the queue both wait for the same failure.
    [AvaloniaTest]
    public async Task A_failure_of_a_waited_output_is_shown_once()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("queue-waited-failure");
        var failing = new FakeOutputContext("a");
        OutputQueue queue = CreateQueue();
        using var notifications = new NotificationCapture(TestShell.Notifications);
        Task encodeButton = AwaitLikeTheExportButton(queue.AddAndWaitAsync(CreateItem(editor, failing)));

        var unreported = new InvalidOperationException("unreported waited failure");
        failing.Fail(unreported);
        await encodeButton.WaitAsync(s_timeout);
        await WaitForIdleAsync(queue);

        Assert.Multiple(() =>
        {
            Assert.That(failing.RunCount, Is.EqualTo(1));
            Assert.That(Messages(notifications, NotificationType.Error), Is.EqualTo(new[] { unreported.Message }));
        });
    }

    [AvaloniaTest]
    public async Task Stop_after_current_lets_the_current_output_finish_and_starts_no_other()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("queue-stop-after");
        FakeOutputContext[] contexts = [new("a"), new("b"), new("c")];
        OutputProfileItem[] items = [.. contexts.Select(context => CreateItem(editor, context))];
        OutputQueue queue = CreateQueue();

        queue.Add([items[0], items[1]]);
        try
        {
            await contexts[0].Started.WaitAsync(s_timeout);
            queue.StopAfterCurrent();
            Assert.That(contexts[0].CancellationRequested, Is.False);

            contexts[0].Finish();
            await WaitForAsync(() => queue.Running.Count == 0);

            Assert.Multiple(() =>
            {
                Assert.That(contexts.Select(context => context.RunCount), Is.EqualTo(new[] { 1, 0, 0 }));
                Assert.That(items[0].Result?.End, Is.EqualTo(OutputEnd.Finished));
                Assert.That(queue.Waiting, Is.EqualTo(new[] { items[1] }), "It stays until more is asked for.");
            });
            AssertWorkspaceMutationAvailable();

            queue.Add([items[2]]);
            contexts[1].Finish();
            contexts[2].Finish();
            await WaitForIdleAsync(queue);

            Assert.That(contexts.Select(context => context.RunCount), Is.EqualTo(new[] { 1, 1, 1 }));
        }
        finally
        {
            await EndAsync(queue, contexts);
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Stop_now_cancels_the_current_output_and_starts_no_other(bool throughTheEntry)
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("queue-stop-now");
        FakeOutputContext[] contexts = [new("a"), new("b")];
        OutputProfileItem current = CreateItem(editor, contexts[0]);
        OutputProfileItem next = CreateItem(editor, contexts[1]);
        OutputQueue queue = CreateQueue();
        var ended = new List<OutputProfileItem>();
        queue.Ended += ended.Add;

        queue.Add([current, next]);
        try
        {
            await contexts[0].Started.WaitAsync(s_timeout);
            if (throughTheEntry)
                ((IRunningOutput)current).StopWithItsQueue();
            else
                queue.StopAll();
            await WaitForAsync(() => queue.Running.Count == 0);

            Assert.Multiple(() =>
            {
                Assert.That(contexts[0].CancellationRequested, Is.True);
                Assert.That(current.IsRunning.Value, Is.False);
                Assert.That(current.Result?.End, Is.EqualTo(OutputEnd.Stopped));
                Assert.That(contexts[1].RunCount, Is.Zero);
                Assert.That(next.Result, Is.Null);
                Assert.That(ended, Is.EqualTo(new[] { current }));
                // StopWithItsQueue leaves the others waiting, StopAll takes them out.
                Assert.That(queue.Waiting, Is.EqualTo(throughTheEntry ? new[] { next } : []));
            });
            AssertWorkspaceMutationAvailable();
        }
        finally
        {
            await EndAsync(queue, contexts);
        }
    }

    [AvaloniaTest]
    public async Task An_output_stopped_on_its_own_lets_the_queue_go_on()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("queue-own-cancel");
        FakeOutputContext[] contexts = [new("a"), new("b")];
        OutputProfileItem first = CreateItem(editor, contexts[0]);
        OutputProfileItem second = CreateItem(editor, contexts[1]);
        OutputQueue queue = CreateQueue();

        queue.Add([first, second]);
        try
        {
            await contexts[0].Started.WaitAsync(s_timeout);
            ((IRunningOutput)first).Stop();
            await contexts[1].Started.WaitAsync(s_timeout);
            contexts[1].Finish();
            await WaitForIdleAsync(queue);

            Assert.Multiple(() =>
            {
                Assert.That(first.Result?.End, Is.EqualTo(OutputEnd.Stopped));
                Assert.That(second.Result?.End, Is.EqualTo(OutputEnd.Finished));
            });
        }
        finally
        {
            await EndAsync(queue, contexts);
        }
    }

    [AvaloniaTest]
    public async Task A_busy_workspace_starts_nothing_and_warns_once()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("queue-busy");
        FakeOutputContext[] contexts = [new("a"), new("b")];
        OutputQueue queue = CreateQueue();

        using var notifications = new NotificationCapture(TestShell.Notifications);
        using (TestShell.Editor.ActiveWorkspace.Value.TryBeginWorktreeMutation()!)
        {
            queue.Add(contexts.Select(context => CreateItem(editor, context)).ToArray());
        }

        Assert.Multiple(() =>
        {
            Assert.That(queue.Running, Is.Empty);
            Assert.That(queue.Waiting, Is.Empty);
            Assert.That(contexts.Select(context => context.RunCount), Is.EqualTo(new[] { 0, 0 }));
            Assert.That(notifications.All.Select(notification => (notification.Type, notification.Message)),
                Is.EqualTo(new[] { (NotificationType.Warning, Strings.Output_WorkspaceBusy) }));
        });
        AssertWorkspaceMutationAvailable();
    }

    [AvaloniaTest]
    public async Task The_control_of_an_output_is_told_when_the_workspace_is_busy()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("queue-refused");
        var context = new FakeOutputContext("a") { CompletesAtOnce = true };
        OutputQueue queue = CreateQueue();
        var execution = new QueuedOutputExecution(CreateItem(editor, context), queue.AddAndWaitAsync, queue.Remove);
        using (TestShell.Editor.ActiveWorkspace.Value.TryBeginWorktreeMutation()!)
        {
            Assert.That((execution.TryStart(out Task? refused), refused), Is.EqualTo((false, (Task?)null)));
        }

        Assert.That(execution.TryStart(out Task? run), Is.True);
        await run!.WaitAsync(s_timeout);
        Assert.That(context.RunCount, Is.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task An_output_that_cannot_start_is_passed_over_with_its_own_warning()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("queue-refused");
        var refused = new FakeOutputContext("a");
        var next = new FakeOutputContext("b") { CompletesAtOnce = true };
        var item = new OutputProfileItem(refused, editor, new RefusingRunHost());
        OutputQueue queue = CreateQueue();
        var ended = new List<OutputProfileItem>();
        queue.Ended += ended.Add;

        using var notifications = new NotificationCapture(TestShell.Notifications);
        Task waited = queue.AddAndWaitAsync(item);
        queue.Add([CreateItem(editor, next)]);
        await WaitForIdleAsync(queue);

        Assert.Multiple(() =>
        {
            Assert.That(waited.IsCanceled, Is.True);
            Assert.That(refused.RunCount, Is.Zero);
            Assert.That(item.Result, Is.Null);
            Assert.That(next.RunCount, Is.EqualTo(1));
            Assert.That(ended, Has.None.SameAs(item));
            Assert.That(Messages(notifications, NotificationType.Warning),
                Is.EqualTo(new[] { Strings.Output_WorkspaceBusy }));
        });
        AssertWorkspaceMutationAvailable();
    }

    [AvaloniaTest]
    public async Task An_output_already_exporting_is_joined_and_not_started_again()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("queue-join");
        var context = new FakeOutputContext("a");
        OutputProfileItem item = CreateItem(editor, context);
        Assert.That(item.TryStart(out Task? execution), Is.True);
        await context.Started.WaitAsync(s_timeout);
        OutputQueue queue = CreateQueue();

        Task waited = queue.AddAndWaitAsync(item);
        try
        {
            Assert.That(queue.Running, Is.EqualTo(new[] { item }));
            context.Finish();
            await execution!.WaitAsync(s_timeout);
            await waited.WaitAsync(s_timeout);

            Assert.That(context.RunCount, Is.EqualTo(1));
        }
        finally
        {
            await EndAsync(queue, [context]);
        }
    }

    [AvaloniaTest]
    public async Task The_queue_holds_the_workspace_between_outputs_and_releases_it_at_the_end()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("queue-lease");
        FakeOutputContext[] contexts = [new("a"), new("b")];
        OutputProfileItem first = CreateItem(editor, contexts[0]);
        OutputProfileItem second = CreateItem(editor, contexts[1]);
        OutputQueue queue = CreateQueue();
        bool? mutationBlockedBetween = null;
        // The queue names the next output before starting it: the first has given back its own lease by then, and the
        // second has not taken one yet.
        queue.Running.CollectionChanged += (_, _) =>
        {
            if (queue.Running.Contains(second))
                mutationBlockedBetween ??= !CanBeginWorkspaceMutation();
        };

        queue.Add([first, second]);
        try
        {
            await contexts[0].Started.WaitAsync(s_timeout);
            contexts[0].Finish();
            await contexts[1].Started.WaitAsync(s_timeout);

            Assert.That(mutationBlockedBetween, Is.True);

            contexts[1].Finish();
            await WaitForIdleAsync(queue);
            AssertWorkspaceMutationAvailable();
        }
        finally
        {
            await EndAsync(queue, contexts);
        }
    }

    // ---- outputs that other computers make

    [AvaloniaTest]
    public async Task Every_computer_makes_one_output_at_a_time()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("queue-computers");
        var started = new List<string>();
        FakeOutputContext[] contexts =
            [new("a", started) { Computer = "studio" }, new("b", started) { Computer = "studio" }, new("c", started), new("d", started), new("e", started) { Computer = "living" }];
        OutputProfileItem[] items = [.. contexts.Select(context => CreateItem(editor, context))];
        OutputQueue queue = CreateQueue();

        queue.Add(items);
        try
        {
            Assert.That(queue.Running, Is.EqualTo(new[] { items[0], items[2], items[4] }));
            contexts[0].Finish();
            await WaitForAsync(() => queue.Running.Contains(items[1]));
            Assert.That(queue.Waiting, Is.EqualTo(new[] { items[3] }));

            // One that is asked for later joins those of its computer.
            queue.StopAfterCurrent();
            contexts[2].Finish();
            await WaitForAsync(() => !queue.Running.Contains(items[2]));
            Assert.That(queue.Waiting, Is.EqualTo(new[] { items[3] }), "Nothing starts after the ones that run.");
            queue.Add([items[3]]);
            Assert.That(queue.Running, Is.EqualTo(new[] { items[4], items[1], items[3] }));
        }
        finally
        {
            await EndAsync(queue, contexts);
        }

        Assert.That(started, Is.EqualTo(new[] { "a", "c", "e", "b", "d" }));
        Assert.That(items.Select(item => item.Result?.Computer), Is.EqualTo(new[] { "studio", "studio", null, null, "living" }));
    }

    // As when an output that waits is set to another computer.
    [AvaloniaTest]
    public async Task One_that_takes_the_place_of_another_starts_when_its_computer_is_free()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("queue-replace-computer");
        FakeOutputContext[] contexts =
            [new("a") { Computer = "studio" }, new("b") { Computer = "studio" }, new("c") { Computer = "living" }, new("d") { Computer = "studio" }, new("e")];
        OutputProfileItem[] items = [.. contexts.Select(context => CreateItem(editor, context))];
        OutputQueue queue = CreateQueue();
        queue.Add([items[0], items[1]]);
        try
        {
            queue.Replace(items[1], items[2]);
            Assert.That(queue.Running, Is.EqualTo(new[] { items[0], items[2] }));

            queue.Add([items[3]]);
            queue.Replace(items[3], items[2]);
            Assert.That(queue.Waiting, Is.EqualTo(new[] { items[3] }), "One that runs is not exported again.");

            queue.StopAfterCurrent();
            queue.Replace(items[3], items[4]);
            Assert.That(queue.Waiting, Is.EqualTo(new[] { items[4] }), "Nothing starts after the ones that run.");
        }
        finally
        {
            await EndAsync(queue, contexts);
        }
    }

    [AvaloniaTest]
    public async Task An_output_of_another_computer_holds_the_workspace_until_everything_was_sent()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("queue-sent");
        var context = new FakeOutputContext("a") { Computer = "studio" };
        OutputQueue queue = CreateQueue();
        queue.Add([CreateItem(editor, context)]);
        try
        {
            AssertWorkspaceMutationBlocked();

            context.Send();
            await WaitForAsync(CanBeginWorkspaceMutation);
            Assert.That(queue.Running, Has.Count.EqualTo(1));
        }
        finally
        {
            await EndAsync(queue, [context]);
        }
    }

    // As when its project opens while the other computer makes it.
    [AvaloniaTest]
    public async Task An_output_that_was_sent_before_does_not_wait_for_the_workspace()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("queue-resumed");
        FakeOutputContext[] contexts = [new("a") { Computer = "studio", WasSent = true }, new("b") { Computer = "living" }];
        OutputProfileItem[] items = [.. contexts.Select(context => CreateItem(editor, context))];
        OutputQueue queue = CreateQueue();
        using (IDisposable? mutation = TestShell.Editor.ActiveWorkspace.Value.TryBeginWorktreeMutation())
        {
            Assert.That(mutation, Is.Not.Null);
            queue.Add(items);
            await WaitForAsync(() => queue.Waiting.Count == 0);
            Assert.That((contexts[0].RunCount, contexts[1].RunCount), Is.EqualTo((1, 0)));
        }

        await EndAsync(queue, contexts);
    }

    [AvaloniaTest]
    public async Task Leaving_the_queue_lets_the_other_computers_go_on()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("queue-leave");
        FakeOutputContext[] contexts = [new("a") { Computer = "studio" }, new("b")];
        OutputProfileItem[] items = [.. contexts.Select(context => CreateItem(editor, context))];
        // From an earlier run.
        items[0].Result = new OutputResult(OutputEnd.Failed, DateTimeOffset.Now, TimeSpan.Zero);
        OutputQueue queue = CreateQueue();
        var ended = new List<OutputProfileItem>();
        queue.Ended += ended.Add;
        queue.Add(items);
        try
        {
            queue.Leave();
            await WaitForAsync(() => ended.Count == 1);

            Assert.That(ended, Is.EqualTo(new[] { items[0] }));
            Assert.That((contexts[0].CancellationRequested, items[0].Result), Is.EqualTo((false, (OutputResult?)null)), "Nothing has come of it yet.");
            Assert.That(queue.Running, Is.EqualTo(new[] { items[1] }));
        }
        finally
        {
            await EndAsync(queue, contexts);
        }
    }

    [AvaloniaTest]
    public async Task An_output_that_is_stopped_with_its_queue_keeps_those_behind_it_from_starting()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("queue-stop-elsewhere");
        FakeOutputContext[] contexts = [new("a") { Computer = "studio" }, new("b") { Computer = "studio" }];
        OutputProfileItem[] items = [.. contexts.Select(context => CreateItem(editor, context))];
        OutputQueue queue = CreateQueue();
        queue.Add(items);
        try
        {
            // The other computer's row stands for it in the lists, so the queue hears of it afterwards.
            contexts[0].StopsQueue = true;
            contexts[0].Fail(new OperationCanceledException());
            await WaitForAsync(() => queue.Running.Count == 0);

            Assert.That((items[0].Result?.End, contexts[1].RunCount), Is.EqualTo(((OutputEnd?)OutputEnd.Stopped, 0)));
            Assert.That(queue.Waiting, Is.EqualTo(new[] { items[1] }));
        }
        finally
        {
            await EndAsync(queue, contexts);
        }
    }

    // A scene that closes ends its queue after the output that runs now, which keeps running.
    [AvaloniaTest]
    public async Task Disposing_the_entries_lets_the_current_output_finish_and_then_releases_the_workspace()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("queue-dispose");
        FakeOutputContext[] contexts = [new("a"), new("b")];
        var service = new OutputService(editor);
        foreach (FakeOutputContext context in contexts)
        {
            service.Items.Add(CreateItem(editor, context));
        }

        OutputQueue queue = CreateQueue();
        OutputProfileItem current = service.Items[0];
        queue.Add(service.Items.ToArray());
        try
        {
            await contexts[0].Started.WaitAsync(s_timeout);
            queue.StopAfterCurrent();
            service.Dispose();

            Assert.Multiple(() =>
            {
                Assert.That(contexts[0].CancellationRequested, Is.False);
                Assert.That(contexts[0].DisposeCount, Is.Zero);
                Assert.That(contexts[1].DisposeCount, Is.EqualTo(1));
            });
            AssertWorkspaceMutationBlocked();

            contexts[0].Finish();
            await WaitForAsync(() => queue.Running.Count == 0);

            Assert.Multiple(() =>
            {
                Assert.That(contexts.Select(context => context.RunCount), Is.EqualTo(new[] { 1, 0 }));
                Assert.That(current.Result?.End, Is.EqualTo(OutputEnd.Finished));
                Assert.That(contexts[0].DisposeCount, Is.EqualTo(1));
            });
            AssertWorkspaceMutationAvailable();
        }
        finally
        {
            service.Dispose();
            await EndAsync(queue, contexts);
        }
    }

    [AvaloniaTest]
    public async Task Removing_a_waiting_output_takes_it_out_of_the_queue()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("queue-remove");
        FakeOutputContext[] contexts = [new("a"), new("b")];
        OutputProfileItem first = CreateItem(editor, contexts[0]);
        OutputProfileItem second = CreateItem(editor, contexts[1]);
        OutputQueue queue = CreateQueue();
        var ended = new List<OutputProfileItem>();
        queue.Ended += ended.Add;

        queue.Add([first]);
        Task waited = queue.AddAndWaitAsync(second);
        try
        {
            queue.Remove(second);

            Assert.Multiple(() =>
            {
                Assert.That(queue.Waiting, Is.Empty);
                Assert.That(waited.IsCanceled, Is.True);
                Assert.That(contexts[0].CancellationRequested, Is.False);
            });

            contexts[0].Finish();
            await WaitForIdleAsync(queue);

            Assert.Multiple(() =>
            {
                Assert.That(contexts[1].RunCount, Is.Zero);
                Assert.That(ended, Is.EqualTo(new[] { first }));
            });
        }
        finally
        {
            await EndAsync(queue, contexts);
        }
    }

    public enum HowItEnds
    {
        Finished,
        Failed,
        Removed,
    }

    [AvaloniaTest]
    public async Task The_task_of_a_waited_output_ends_as_the_output_does([Values] HowItEnds how)
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("queue-wait");
        var context = new FakeOutputContext("a");
        OutputProfileItem item = CreateItem(editor, context);
        OutputQueue queue = CreateQueue();
        var failure = new InvalidOperationException("waited failure");
        OutputFailureReporting.MarkFailureAsReported(failure);

        Task waited = queue.AddAndWaitAsync(item);
        try
        {
            await context.Started.WaitAsync(s_timeout);
            Assert.That(waited.IsCompleted, Is.False);

            switch (how)
            {
                case HowItEnds.Finished:
                    context.Finish();
                    break;
                case HowItEnds.Failed:
                    context.Fail(failure);
                    break;
                default:
                    queue.Remove(item);
                    break;
            }

            await Task.WhenAny(waited).WaitAsync(s_timeout);

            Assert.Multiple(() =>
            {
                Assert.That(waited.IsCompletedSuccessfully, Is.EqualTo(how == HowItEnds.Finished));
                Assert.That(waited.IsCanceled, Is.EqualTo(how == HowItEnds.Removed));
                Assert.That(waited.Exception?.InnerException, Is.SameAs(how == HowItEnds.Failed ? failure : null));
                Assert.That(context.CancellationRequested, Is.EqualTo(how == HowItEnds.Removed));
            });
        }
        finally
        {
            await EndAsync(queue, [context]);
        }
    }

    [AvaloniaTest]
    public async Task An_output_that_failed_can_be_asked_for_again()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("queue-again");
        using var service = new OutputService(editor);
        // Neither has a destination file.
        OutputProfileItem[] items =
        [
            service.Create(SceneOutputExtension.Instance)!,
            service.Create(SceneOutputExtension.Instance)!,
        ];
        foreach (OutputProfileItem item in items)
        {
            service.Items.Add(item);
        }

        OutputQueue queue = CreateQueue();
        using var notifications = new NotificationCapture(TestShell.Notifications);
        queue.Add(items);
        await WaitForIdleAsync(queue);
        queue.Add(items);
        await WaitForIdleAsync(queue);

        string[] missing = items
            .Select(item => Format(Strings.Output_DestinationMissing, item.Context.Name.Value))
            .ToArray();
        // Each output reports its own failure once per run, and the queue adds none.
        Assert.That(Messages(notifications, NotificationType.Error), Is.EqualTo(missing.Concat(missing)));
        Assert.That(items.Select(item => item.Result?.Error), Is.EqualTo(missing));
        AssertWorkspaceMutationAvailable();
    }

    [AvaloniaTest]
    public async Task The_result_is_saved_with_the_entry_and_restored()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("queue-result");
        const int packageId = 6191001;
        var extension = new FakeOutputExtension();
        editor.ExtensionProvider.AddExtensions(packageId, [extension]);
        try
        {
            var failure = new InvalidOperationException("result failure");
            OutputFailureReporting.MarkFailureAsReported(failure);
            FakeOutputContext[] contexts =
            [
                new("finished") { Target = editor.Scene, Owner = extension, CompletesAtOnce = true },
                new("stopped") { Target = editor.Scene, Owner = extension },
                new("failed") { Target = editor.Scene, Owner = extension, AsynchronousFailure = failure },
                new("never") { Target = editor.Scene, Owner = extension },
            ];
            OutputResult?[] results;
            using (var service = new OutputService(editor))
            {
                service.RestoreItems();
                foreach (FakeOutputContext context in contexts)
                {
                    service.Items.Add(CreateItem(editor, context));
                }

                OutputQueue queue = CreateQueue();
                queue.Add(service.Items.Take(3).ToArray());
                await contexts[1].Started.WaitAsync(s_timeout);
                service.Items[1].Cancel();
                await WaitForIdleAsync(queue);
                results = [.. service.Items.Select(item => item.Result)];
                service.SaveItems();
            }

            Assert.Multiple(() =>
            {
                Assert.That(results.Select(result => result?.End),
                    Is.EqualTo(new OutputEnd?[] { OutputEnd.Finished, OutputEnd.Stopped, OutputEnd.Failed, null }));
                Assert.That(results[2]!.Error, Is.EqualTo(failure.Message));
            });
            JsonArray saved = JsonNode.Parse(File.ReadAllText(ProfilePath(editor)))!.AsArray();
            Assert.That(saved.Select(entry => entry!.AsObject().ContainsKey("Result")),
                Is.EqualTo(new[] { true, true, true, false }));

            using var restored = new OutputService(editor);
            restored.RestoreItems();
            // The time it took is saved in seconds, which can lose a tick.
            Assert.That(restored.Items.Select(item => item.Result is { } result ? result with { Took = default } : null),
                Is.EqualTo(results.Select(result => result is null ? null : result with { Took = default })));
            Assert.That(restored.Items.Take(3).Select(item => item.Result!.Took),
                Is.EqualTo(results.Take(3).Select(result => result!.Took)).Within(TimeSpan.FromMilliseconds(1)));
        }
        finally
        {
            editor.ExtensionProvider.RemoveExtensions(packageId);
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task An_output_without_a_destination_or_an_encoder_names_what_is_missing(bool hasDestination)
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("queue-missing");
        using var output = new OutputViewModel(editor);
        output.Name.Value = "Delivery";
        if (hasDestination)
        {
            output.DestinationFile.Value = Path.Combine(TestShell.NewWorkspace("queue-missing"), "out.mp4");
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
            Assert.That(Messages(notifications, NotificationType.Error), Is.EqualTo(new[] { expected }));
        });
    }

    private static OutputQueue CreateQueue()
        => new(TestShell.Editor.ActiveWorkspace.Value, TestShell.Notifications);

    private static OutputProfileItem CreateItem(EditViewModel editor, FakeOutputContext context)
        => new(context, editor, TestShell.Editor.ActiveWorkspace.Value);

    // The queue gives back its lease as it goes idle, on the UI thread that looks here.
    private static Task WaitForIdleAsync(OutputQueue queue)
        => WaitForAsync(() => queue.Running.Count == 0 && queue.Waiting.Count == 0);

    private static Task WaitForAsync(Func<bool> condition)
        => HeadlessTestHelpers.WaitUntilAsync(condition, s_timeout);

    // What the Export button of an output does with the export it started.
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

    // Lets every output end and waits for the queue, so that a failed assertion leaves no export behind.
    private static async Task EndAsync(OutputQueue queue, IEnumerable<FakeOutputContext> contexts)
    {
        queue.StopAll();
        foreach (FakeOutputContext context in contexts)
        {
            context.Finish();
        }

        await WaitForIdleAsync(queue);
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

    private sealed class FakeOutputExtension : OutputExtension
    {
        public override bool IsSupported(Type type) => true;

        public override bool TryCreateControl(
            IEditorContext editorContext,
            IOutputContext context,
            IOutputExecutionController execution,
            [NotNullWhen(true)] out Control? control)
        {
            control = null;
            return false;
        }

        public override bool TryCreateContext(
            IEditorContext editorContext,
            [NotNullWhen(true)] out IOutputContext? context)
        {
            context = new FakeOutputContext("restored") { Target = editorContext.Object, Owner = this };
            return true;
        }
    }

    // Computer is another one that makes the output, or null for this one.
    private sealed class FakeOutputContext(string name, List<string>? started = null) : IOutputContext, IOutputElsewhere
    {
        private readonly TaskCompletionSource _sent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CancellationToken _cancellationToken;

        public OutputExtension? Owner { get; init; }

        public CoreObject? Target { get; init; }

        public OutputExtension Extension => Owner ?? SceneOutputExtension.Instance;

        public CoreObject Object => Target ?? (field ??= new TestCoreObject
        {
            Uri = new Uri(Path.Combine(BeutlHomeIsolation.CurrentHome!, $"{name}.scene"))
        });

        public IReactiveProperty<string> Name { get; } = new ReactivePropertySlim<string>(name);

        public int RunCount { get; private set; }

        public int DisposeCount { get; private set; }

        public Task Started => _started.Task;

        public bool CancellationRequested => _cancellationToken.IsCancellationRequested;

        public bool CompletesAtOnce { get; init; }

        public Exception? AsynchronousFailure { get; init; }

        public string? Computer { get; init; }

        public bool WasSent { get; init; }

        public bool HasLeft { get; private set; }

        public bool StopsQueue { get; set; }

        string? IOutputElsewhere.ComputerKey => Computer;

        string? IOutputElsewhere.ComputerName => Computer;

        Guid IOutputElsewhere.Id { get; } = Guid.NewGuid();

        Task IOutputElsewhere.Sent => _sent.Task;

        public void Send() => _sent.TrySetResult();

        void IOutputElsewhere.Leave()
        {
            HasLeft = true;
            Finish();
        }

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

        public void Dispose() => DisposeCount++;

        public void WriteToJson(JsonObject json)
        {
        }

        public void ReadFromJson(JsonObject json)
        {
        }
    }

    private sealed class RefusingRunHost : IOutputRunHost
    {
        public IDisposable? TryBeginOutputOperation() => null;

        public IDisposable TrackRunningOutput(OutputProfileItem item) => System.Reactive.Disposables.Disposable.Empty;

        public IRunningOutput? FindRunningOutputWriting(string destination) => null;
    }
}
