using System.Collections.Concurrent;
using System.Globalization;
using System.Reactive.Disposables;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Language;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

// The limits of a provider's plan: the details of the context meter, the notice above the composer, and messages that wait for
// a reset.
public sealed class AgentTabUsageLimitTests
{
    private const int Hours5 = 300;
    private const int Week = 10080;

    [Test]
    public void LimitsAndTimesReadAsPeopleSayThem()
    {
        var previous = CultureInfo.CurrentUICulture;
        var previousFormat = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ja-JP");
        try
        {
            static string Name(int? minutes, string? model = null) => AgentUsageFormat.Name(new(0, minutes, Model: model));
            var later = DateTimeOffset.Now.AddDays(3).ToLocalTime();
            Assert.Multiple(() =>
            {
                Assert.That(new[] { Name(300), Name(299), Name(Week), Name(30 * 24 * 60), Name(null), Name(Week, "Fable") }, Is.EqualTo(new[]
                    { "5時間の上限", "5時間の上限", "1週間の上限", "30日間の上限", "利用上限", "1週間の上限 (Fable)" }));
                Assert.That(AgentUsageFormat.Percent(99.6), Is.EqualTo("99%"), "Only a limit that is used up reads as 100%.");
                Assert.That(new[] { 0.5, 72, 24 * 60 * 3 + 160 }.Select(minutes => AgentUsageFormat.Remaining(TimeSpan.FromMinutes(minutes))),
                    Is.EqualTo(new[] { "1分", "1時間12分", "3日2時間" }));
                Assert.That(AgentUsageFormat.Time(DateTimeOffset.Now), Does.Match(@"^\d{1,2}:\d\d$"));
                Assert.That(AgentUsageFormat.Time(later), Does.StartWith($"{later.Month}月{later.Day}日 "));
            });
        }
        finally
        {
            CultureInfo.CurrentCulture = previousFormat;
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [AvaloniaTest]
    public async Task QueueRetentionAfterRenameKeepsNotesAndMentionTokensInOrder()
    {
        await using var workspace = new AgentTabTestWorkspace();
        await File.WriteAllTextAsync(workspace.ProjectPath, JsonSerializer.Serialize(new { Id = Guid.NewGuid() }));
        var project = workspace.ThreadSessions.ForProject(workspace.ProjectPath);
        Guid id = Guid.NewGuid();
        var controller = project.GetOrCreate(workspace, id);
        var first = new AgentContextMention(AgentContextMentionKind.Scene, "one", Token: "@one", StartSeconds: 3);
        var last = new AgentContextMention(AgentContextMentionKind.Scene, "two", Token: "@two");
        var image = await workspace.SavePastedTextAsync("note", default);
        var note = new AgentReviewNote(Guid.NewGuid(), 1, ImagePath: image.Path);
        await project.SaveDraftByKeyAsync(AgentDraftStore.Key(id), new("@two", [], false, [last]));
        await controller.SubmitAsync(new AgentQueuedMessage(workspace.Editor, workspace.ProviderDescriptors[0],
            "@one", true, [], [], [first], [note])
        { SendAt = DateTimeOffset.UtcNow.AddDays(1) });
        string renamed = workspace.ProjectPath + ".renamed";
        File.Move(workspace.ProjectPath, renamed);
        workspace.ThreadSessions.StopTurnsOfProjectsNotLoaded(path => path == renamed, "renamed");
        await HeadlessTestHelpers.WaitUntilAsync(() => !project.IsLeaving);
        var store = new AgentDraftStore(workspace.Root);
        var draft = (await store.LoadByKeyAsync(renamed, AgentDraftStore.Key(id))).Draft;
        Assert.That(draft?.Prompt, Is.EqualTo("@one\n\n@two"));
        Assert.That(draft!.Mentions, Is.EqualTo(new[] { first, last }));
        Assert.That(draft.Notes, Is.EqualTo(new[] { note }));
        Assert.That(draft.IncludeSceneContext, Is.True);
        await store.SaveByKeyAsync(renamed, AgentDraftStore.Key(id), null);
        await workspace.ThreadSessions.DisposeAsync();
        Assert.That((await store.LoadByKeyAsync(renamed, AgentDraftStore.Key(id))).Draft, Is.Null);
    }

    [AvaloniaTest]
    [TestCase(true, false)]
    [TestCase(false, false)]
    [TestCase(true, true)]
    [TestCase(false, true)]
    public async Task ScheduledRetentionInDraft(bool refused, bool leave)
    {
        await using var workspace = new AgentTabTestWorkspace();
        var resetsAt = DateTimeOffset.UtcNow.AddDays(2);
        if (!refused)
            workspace.Bridge.PlanLimits = [new(100, Week, resetsAt, IsReached: true)];
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        if (refused)
        {
            model.Prompt = "initial";
            await model.SendAsync();
            LimitTurns(workspace, resetsAt);
        }
        await model.PasteTextAsync("keep");
        string file = model.Attachments.Single().Path;
        model.Prompt = "first";
        if (refused)
            await model.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => model.UsageNotice is { CanSend: true });
        await model.SendLimitedAsync();
        Guid id = model.SelectedThread!.Id;
        var project = workspace.ThreadSessions.ForProject(workspace.ProjectPath);
        await project.Find(id)!.SubmitAsync(QueuedMessage(workspace, resetsAt));
        model.Prompt = "draft";
        if (leave)
        {
            workspace.ThreadSessions.StopTurnsOfProjectsNotLoaded(_ => false, "left");
            workspace.ThreadSessions.StopTurnsOfProjectsNotLoaded(_ => false, "left");
        }
        await workspace.ThreadSessions.DisposeAsync();
        var saved = await new AgentDraftStore(workspace.Root).LoadByKeyAsync(workspace.ProjectPath, AgentDraftStore.Key(id));
        Assert.That(saved.Draft?.Prompt, Is.EqualTo("first\n\nLater\n\ndraft"));
        Assert.That(saved.Draft!.GetFilePaths(), Is.EqualTo(new[] { file }));
        Assert.That(File.Exists(file), Is.True);
    }

    [AvaloniaTest]
    public async Task TheMeterShowsWhatIsLeftOfThePlanAsTheUserBeginsToWrite()
    {
        using var ui = new AgentTabPhase5Tests.JapaneseDock();
        await using var workspace = new AgentTabTestWorkspace();
        var resetsAt = DateTimeOffset.UtcNow.AddMinutes(100);
        workspace.Bridge.PlanLimits = [new(62, Hours5, resetsAt), new(31, Week, resetsAt.AddDays(3)), new(4, Week, resetsAt.AddDays(3), "Spark")];
        await workspace.ThreadSessions.ForProject(workspace.ProjectPath).SaveDraftByKeyAsync(AgentDraftStore.DefaultDraftKey,
            new AgentDraft("終", []));
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var (view, window) = Open(model);
        try
        {
            Assert.That((model.Prompt, model.ShowContextMeter, workspace.Bridge.PlanRequests), Is.EqualTo(("終", false, 0)),
                "No CLI starts for a tab that is only open, even with a draft in it.");

            model.Prompt = "終盤";
            await HeadlessTestHelpers.WaitUntilAsync(() => model.HasUsageLimits);
            model.Prompt = "終盤のテンポを上げて";
            HeadlessTestHelpers.Render(4);
            var meter = view.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "ContextMeter");
            Assert.Multiple(() =>
            {
                Assert.That(workspace.Bridge.PlanRequests, Is.EqualTo(1));
                Assert.That(meter.IsEffectivelyVisible, Is.True);
                Assert.That(model.ShowContextMeterLabel, Is.True);
                Assert.That(model.UsageLimits.Select(row => row.UsedPercent), Is.EqualTo(new[] { 62, 31, 4 }));
                Assert.That(model.UsageLimits[2].Label, Does.EndWith("(Spark)"));
                Assert.That(model.UsageNotice, Is.Null, "Nothing is said while enough is left.");
            });

            ToolTip.SetIsOpen(meter, true);
            HeadlessTestHelpers.Render(4);
            Capture(window, "usage-meter");
            ToolTip.SetIsOpen(meter, false);
        }
        finally
        {
            Close(window);
        }
    }

    [AvaloniaTest]
    public async Task ANoticeSaysThatLittleIsLeftUntilTheUserClosesItInAnyTab()
    {
        using var ui = new AgentTabPhase5Tests.JapaneseDock();
        await using var workspace = new AgentTabTestWorkspace();
        var resetsAt = DateTimeOffset.UtcNow.AddMinutes(100);
        workspace.Bridge.PlanLimits = [new(86.4, Hours5, resetsAt), new(31, Week, resetsAt.AddDays(3)), new(97, Week, resetsAt.AddDays(3), "Spark")];
        using var model = workspace.CreateWorkspace(workspace.Editor);
        using var other = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        await other.InitializeAsync();
        var (view, window) = Open(model);
        try
        {
            model.Prompt = "終盤のテンポを上げて";
            await HeadlessTestHelpers.WaitUntilAsync(() => model.HasUsageNotice && other.HasUsageNotice);
            HeadlessTestHelpers.Render(8);
            Capture(window, "usage-warning");
            Assert.Multiple(() =>
            {
                Assert.That(model.UsageNotice, Has.Property("IsWarning").True.And.Property("HasDetail").True.And.Property("HasActions").False);
                Assert.That(model.UsageNotice!.Title, Does.Contain("86"), "The limit of a model that is not chosen does not count.");
                Assert.That(Visible<Button>(view, "SendLimited"), Is.Null);
            });

            Click(Visible<Button>(view, "CloseNotice")!);
            Assert.That((model.UsageNotice, other.UsageNotice), Is.EqualTo(((AgentUsageNotice?)null, (AgentUsageNotice?)null)));

            // It stays closed as more is used, and comes back once the limit is reached.
            await RunAsync(workspace, other, [new(95, Hours5, resetsAt.AddSeconds(1))]);
            Assert.That(model.UsageNotice, Is.Null);
            await RunAsync(workspace, other, [new(100, Hours5, resetsAt, IsReached: true)]);
            await HeadlessTestHelpers.WaitUntilAsync(() => model.HasUsageNotice);
            Assert.That(model.UsageNotice!.Kind, Is.EqualTo(AgentUsageNoticeKind.Reached));
        }
        finally
        {
            Close(window);
        }
    }

    [AvaloniaTest]
    public async Task AMessageThatTheLimitRefusedCanWaitForTheReset()
    {
        using var ui = new AgentTabPhase5Tests.JapaneseDock();
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var resetsAt = DateTimeOffset.UtcNow.AddMinutes(72);
        var (view, window) = Open(model);
        try
        {
            model.Prompt = "オープニングを整えて";
            await model.SendAsync();
            LimitTurns(workspace, resetsAt);
            model.Prompt = "終盤のテンポを上げて";
            await model.SendAsync();
            await HeadlessTestHelpers.WaitUntilAsync(() => model.UsageNotice is { CanSend: true });
            HeadlessTestHelpers.Render(8);
            Capture(window, "usage-reached");
            Assert.Multiple(() =>
            {
                Assert.That(model.UsageNotice, Has.Property("IsReached").True.And.Property("CanChooseModel").True);
                Assert.That(model.UsageNotice!.Title, Does.Contain("Codex"));
                Assert.That(model.Diagnostic, Is.Null, "The notice stands for the failure.");
                Assert.That(Visible<Button>(view, "SendLimited")!.Content, Is.EqualTo(model.UsageNotice.SendLabel));
            });

            Click(Visible<Button>(view, "SendLimited")!);
            await HeadlessTestHelpers.WaitUntilAsync(() => model.HasQueuedMessages);
            Assert.That(model.Diagnostic, Is.Null);
            HeadlessTestHelpers.Render(8);
            Capture(window, "usage-scheduled");
            var message = model.QueuedMessages.Single();
            Assert.Multiple(() =>
            {
                Assert.That(message.Text, Is.EqualTo("終盤のテンポを上げて"));
                Assert.That(message.SendAt, Is.EqualTo(resetsAt));
                Assert.That(Visible<TextBlock>(view, "SendAtText"), Is.Not.Null);
                Assert.That(model.Timeline.OfType<AgentUserItem>().Select(item => item.Text), Is.EqualTo(new[] { "オープニングを整えて" }),
                    "The turn did nothing, so it leaves the thread.");
                Assert.That(model.UsageNotice, Has.Property("IsReached").True.And.Property("CanSend").False);
            });

            // Neither the clock nor another message sends it before its time.
            workspace.Bridge.Failure = null;
            model.Controller!.SendScheduled();
            model.Prompt = "字幕を直して";
            await model.SendAsync();
            Assert.That((model.QueuedMessages.Count, workspace.Submissions.Count), Is.EqualTo((1, 3)));

            message.SendAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            model.Controller.SendScheduled();
            await HeadlessTestHelpers.WaitUntilAsync(() => !model.IsRunning && !model.HasQueuedMessages);
            Assert.That(workspace.Submissions[^1].Prompt, Is.EqualTo("終盤のテンポを上げて"));
        }
        finally
        {
            Close(window);
        }
    }

    [AvaloniaTest]
    public async Task ATurnThatTheLimitCutOffGoesOnInsteadOfStartingOver()
    {
        using var ui = new AgentTabPhase5Tests.JapaneseDock();
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var resetsAt = DateTimeOffset.UtcNow.AddMinutes(72);
        LimitTurns(workspace, resetsAt);
        workspace.Bridge.Script = (request, _) =>
        {
            workspace.Bridge.Emit(new AgentAssistantMessageCompleted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, "3つ目までつなぎました。"));
            return Task.CompletedTask;
        };
        model.Prompt = "全部のカットをつないで";
        await model.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => model.UsageNotice is { CanSend: true });

        await model.SendLimitedAsync();
        Assert.Multiple(() =>
        {
            Assert.That(model.QueuedMessages.Single(), Has.Property("Text").EqualTo(AgentStrings.UsageLimitContinue).And.Property("SendAt").EqualTo(resetsAt));
            Assert.That(model.Timeline.OfType<AgentAssistantItem>().Single().Text, Is.EqualTo("3つ目までつなぎました。"));
            Assert.That(model.UsageNotice!.CanSend, Is.False, "It waits already.");
        });

        // Another thread of the project can take the same limit up at once, and the project can be closed before the time comes.
        model.Controller!.CancelSchedule();
        Assert.That((model.QueuedMessages.Single().SendAt, model.UsageNotice!.CanSend), Is.EqualTo(((DateTimeOffset?)null, true)));
    }

    [AvaloniaTest]
    public async Task OnceTheLimitIsOutOfTheWayTheStoppedMessageCanBeSentAgain()
    {
        using var ui = new AgentTabPhase5Tests.JapaneseDock();
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var (view, window) = Open(model);
        try
        {
            LimitTurns(workspace, DateTimeOffset.UtcNow.AddHours(1));
            model.Prompt = "終盤のテンポを上げて";
            await model.SendAsync();
            await HeadlessTestHelpers.WaitUntilAsync(() => model.UsageNotice is { IsReached: true });

            // The user does nothing until the limit has reset.
            workspace.Bridge.Emit(new AgentUsageLimitsChanged(model.SelectedThread!.Id, null, DateTimeOffset.UtcNow,
                [new(100, Hours5, DateTimeOffset.UtcNow.AddSeconds(-1), IsReached: true)]));
            await HeadlessTestHelpers.WaitUntilAsync(() => model.UsageNotice is { Kind: AgentUsageNoticeKind.Stopped });
            HeadlessTestHelpers.Render(6);
            Capture(window, "usage-stopped");
            workspace.Bridge.Failure = null;
            Click(Visible<Button>(view, "SendLimited")!);
            await HeadlessTestHelpers.WaitUntilAsync(() => workspace.Submissions.Count == 2 && !model.IsRunning);
            Assert.Multiple(() =>
            {
                Assert.That(workspace.Submissions[^1].Prompt, Is.EqualTo("終盤のテンポを上げて"));
                Assert.That(model.Timeline.OfType<AgentUserItem>().ToArray(), Has.Length.EqualTo(1));
                Assert.That(model.UsageNotice, Is.Null);
            });
        }
        finally
        {
            Close(window);
        }
    }

    [AvaloniaTest]
    public async Task WhatIsWrittenUnderAReachedLimitCanWaitInANewThreadAndBeSentEarlier()
    {
        await using var workspace = new AgentTabTestWorkspace();
        var resetsAt = DateTimeOffset.UtcNow.AddDays(2);
        workspace.Bridge.PlanLimits = [new(100, Week, resetsAt, IsReached: true)];
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        model.Prompt = "Tighten the ending";
        await HeadlessTestHelpers.WaitUntilAsync(() => model.UsageNotice is { CanSend: true });
        model.Prompt = "";
        Assert.That(model.UsageNotice!.CanSend, Is.False, "There is nothing to send.");

        model.Prompt = "Tighten the ending, please";
        await model.SendLimitedAsync();
        Assert.Multiple(() =>
        {
            Assert.That(model.SelectedThread!.Title, Does.Contain("Tighten"));
            Assert.That(model.Prompt, Is.Null);
            Assert.That(model.QueuedMessages.Single().SendAt, Is.EqualTo(resetsAt));
            Assert.That(workspace.Submissions, Is.Empty);
        });

        // Closing the project cancels the schedule and restores the message to the composer.
        string?[] labels = [];
        model.QueuedMessages.Single().PropertyChanged += (sender, e) =>
        {
            if (e.PropertyName == nameof(AgentQueuedMessage.SendAtLabel))
                labels = [.. labels, ((AgentQueuedMessage)sender!).SendAtLabel];
        };
        workspace.ThreadSessions.StopTurnsOfProjectsNotLoaded(_ => false, "closed");
        await HeadlessTestHelpers.WaitUntilAsync(() => !model.HasQueuedMessages);
        Assert.That(model.Prompt, Is.EqualTo("Tighten the ending, please"));
        Assert.That(labels, Is.EqualTo(new string?[] { null }));
        await model.SendAsync();
        Assert.That(workspace.Submissions.Single().Prompt, Is.EqualTo("Tighten the ending, please"));
    }

    [AvaloniaTest]
    public async Task AProviderWithoutAPlanShowsNothingAndIsNotAskedAgain()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        model.Prompt = "Hello";
        await HeadlessTestHelpers.WaitUntilAsync(() => workspace.Runtime.GetUsageLimits(AgentProviderDescriptor.Codex.Id) is not null);
        model.Prompt = "Hello again";
        await model.RequestUsageLimitsAsync();
        HeadlessTestHelpers.Settle();
        Assert.That((workspace.Bridge.PlanRequests, model.ShowContextMeter, model.HasUsageNotice), Is.EqualTo((1, false, false)));

        // A failure that no limit of a plan stands behind keeps its own card.
        workspace.Bridge.Failure = request => new(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, "429 Too many requests");
        await model.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => model.Diagnostic is not null);
        Assert.That((model.Diagnostic!.Issue.Kind, model.HasUsageNotice), Is.EqualTo((AgentDiagnosticKind.RateLimited, false)));
    }

    [AvaloniaTest]
    public async Task OpeningAThreadThatALimitStoppedAsksTheProviderOfThatThread()
    {
        await using var workspace = new AgentTabTestWorkspace
        {
            ProviderDescriptors =
            [
                AgentProviderDescriptor.Codex with { Command = Environment.ProcessPath! },
                AgentProviderDescriptor.ClaudeCode with { Command = Environment.ProcessPath! }
            ]
        };
        var stopped = await workspace.Runtime.CreateThreadAsync(
            workspace.ProjectPath, workspace.ProviderDescriptors[1], "Stopped", AgentPermissionMode.Auto);
        var store = new AgentThreadStore(workspace.Root);
        Guid turn = Guid.NewGuid();
        await store.AppendAsync(workspace.ProjectPath, new AgentUserMessage(stopped.Id, turn, DateTimeOffset.UtcNow, "Cut it"));
        await store.AppendAsync(workspace.ProjectPath, new AgentTurnFailed(stopped.Id, turn, DateTimeOffset.UtcNow, "You've hit your limit.",
            AgentDiagnosticKind.RateLimited));
        await workspace.Runtime.CreateThreadAsync(workspace.ProjectPath, workspace.ProviderDescriptors[0], "Newer", AgentPermissionMode.Auto);
        workspace.Bridge.PlanLimits = [new(100, Week, DateTimeOffset.UtcNow.AddDays(2), IsReached: true)];
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        Assert.That(model.SelectedThread!.Title, Is.EqualTo("Newer"));

        await model.SelectThreadAsync(stopped);
        await HeadlessTestHelpers.WaitUntilAsync(() => model.UsageNotice is { IsReached: true, CanSend: true });
        Assert.That(workspace.Runtime.GetUsageLimits(AgentProviderDescriptor.Codex.Id), Is.Null);
    }

    [AvaloniaTest]
    public async Task AMessageScheduledInAThreadThatNeverRanHoldsOneLeaseWithoutRunning()
    {
        await using var workspace = new AgentTabTestWorkspace();
        var resetsAt = DateTimeOffset.UtcNow.AddDays(2);
        workspace.Bridge.PlanLimits = [new(100, Week, resetsAt, IsReached: true)];
        LeaseCounter leases = TrackLeases(workspace);
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        model.Prompt = "Tighten the ending";
        await HeadlessTestHelpers.WaitUntilAsync(() => model.UsageNotice is { CanSend: true });
        await model.SendLimitedAsync();

        Assert.Multiple(() =>
        {
            Assert.That(model.QueuedMessages.Single().SendAt, Is.EqualTo(resetsAt));
            Assert.That((leases.Held, leases.Begun), Is.EqualTo((1, 1)));
            Assert.That(workspace.ThreadSessions.ForProject(workspace.ProjectPath).RunningCount, Is.Zero);
            Assert.That(workspace.Submissions, Is.Empty, "The thread never ran.");
        });
    }

    [AvaloniaTest]
    public async Task AWaitingMessageKeepsItsLeaseWhenTheUserOpensANewThread()
    {
        await using var workspace = new AgentTabTestWorkspace();
        var resetsAt = DateTimeOffset.UtcNow.AddDays(2);
        workspace.Bridge.PlanLimits = [new(100, Week, resetsAt, IsReached: true)];
        LeaseCounter leases = TrackLeases(workspace);
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        model.Prompt = "Tighten the ending";
        await HeadlessTestHelpers.WaitUntilAsync(() => model.UsageNotice is { CanSend: true });
        await model.SendLimitedAsync();
        Guid waiting = model.SelectedThread!.Id;
        AgentProjectThreadSessions project = workspace.ThreadSessions.ForProject(workspace.ProjectPath);

        await model.NewThreadAsync();

        Assert.Multiple(() =>
        {
            Assert.That(project.Find(waiting), Is.Not.Null, "Its controller stays for the message it waits with.");
            Assert.That(project.HasScheduledMessages, Is.True);
            Assert.That(model.QueuedMessages, Is.Empty, "No tab shows the waiting thread.");
            Assert.That((leases.Held, leases.Begun), Is.EqualTo((1, 1)));
        });
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task WaitingMessagesKeepOneLeaseUntilTheLastIsRemoved(bool inTwoThreads)
    {
        await using var workspace = new AgentTabTestWorkspace();
        LeaseCounter leases = TrackLeases(workspace);
        AgentProjectThreadSessions project = workspace.ThreadSessions.ForProject(workspace.ProjectPath);
        var resetsAt = DateTimeOffset.UtcNow.AddDays(2);
        AgentThreadController first = project.GetOrCreate(workspace, Guid.NewGuid());
        AgentThreadController second = inTwoThreads ? project.GetOrCreate(workspace, Guid.NewGuid()) : first;
        AgentQueuedMessage firstMessage = QueuedMessage(workspace, resetsAt);
        AgentQueuedMessage secondMessage = QueuedMessage(workspace, resetsAt);
        await first.SubmitAsync(firstMessage);
        await second.SubmitAsync(secondMessage);
        Assert.Multiple(() =>
        {
            Assert.That((leases.Held, leases.Begun), Is.EqualTo((1, 1)));
            Assert.That(project.RunningCount, Is.Zero);
        });

        Assert.That(first.RemoveQueuedMessage(firstMessage), Is.True);
        Assert.That((leases.Held, leases.Begun), Is.EqualTo((1, 1)), "The other message still waits.");

        Assert.That(second.RemoveQueuedMessage(secondMessage), Is.True);
        Assert.That((leases.Held, leases.Begun), Is.EqualTo((0, 1)), "The last message ended the lease.");
    }

    [AvaloniaTest]
    public async Task ADueMessageBecomesATurnWithoutEndingAndBeginningTheLease()
    {
        await using var workspace = new AgentTabTestWorkspace();
        var resetsAt = DateTimeOffset.UtcNow.AddDays(2);
        workspace.Bridge.PlanLimits = [new(100, Week, resetsAt, IsReached: true)];
        LeaseCounter leases = TrackLeases(workspace);
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        model.Prompt = "Tighten the ending";
        await HeadlessTestHelpers.WaitUntilAsync(() => model.UsageNotice is { CanSend: true });
        await model.SendLimitedAsync();
        Assert.That((leases.Held, leases.Begun), Is.EqualTo((1, 1)), "The waiting message holds the lease.");
        var message = model.QueuedMessages.Single();
        var turnStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        workspace.Bridge.Script = async (_, ct) =>
        {
            turnStarted.TrySetResult();
            await release.Task.WaitAsync(ct);
        };

        message.SendAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        model.Controller!.SendScheduled();
        await turnStarted.Task.WaitAsync(TestLimits.Hang);
        Assert.Multiple(() =>
        {
            Assert.That(model.IsRunning, Is.True);
            Assert.That((leases.Held, leases.Begun), Is.EqualTo((1, 1)), "The lease passes from the schedule to the turn.");
            Assert.That(workspace.ThreadSessions.ForProject(workspace.ProjectPath).RunningCount, Is.EqualTo(1));
        });

        release.SetResult();
        await HeadlessTestHelpers.WaitUntilAsync(() => !model.IsRunning);
        Assert.Multiple(() =>
        {
            Assert.That((leases.Held, leases.Begun), Is.EqualTo((0, 1)), "The turn ended the one lease.");
            Assert.That(workspace.Submissions.Single().Prompt, Is.EqualTo("Tighten the ending"));
        });
    }

    [AvaloniaTest]
    public async Task SendingAWaitingMessageNowEndsTheLeaseAfterItsTurn()
    {
        await using var workspace = new AgentTabTestWorkspace();
        var resetsAt = DateTimeOffset.UtcNow.AddDays(2);
        workspace.Bridge.PlanLimits = [new(100, Week, resetsAt, IsReached: true)];
        LeaseCounter leases = TrackLeases(workspace);
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        model.Prompt = "Tighten the ending";
        await HeadlessTestHelpers.WaitUntilAsync(() => model.UsageNotice is { CanSend: true });
        await model.SendLimitedAsync();
        Assert.That((leases.Held, leases.Begun), Is.EqualTo((1, 1)));

        await model.PromoteQueuedMessageAsync(model.QueuedMessages.Single());

        Assert.Multiple(() =>
        {
            Assert.That(model.QueuedMessages, Is.Empty);
            Assert.That(workspace.Submissions.Single().Prompt, Is.EqualTo("Tighten the ending"));
            Assert.That((leases.Held, leases.Begun), Is.EqualTo((0, 1)), "The one lease became the turn.");
        });
    }

    [AvaloniaTest]
    public async Task AQueuedMessageWithoutATimeHoldsNoLeaseOnceItsTurnIsStopped()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        LeaseCounter leases = TrackLeases(workspace);
        workspace.Bridge.Script = async (_, ct) => await Task.Delay(Timeout.Infinite, ct);
        model.Prompt = "Render the intro.";
        Task run = model.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => model.IsRunning);
        Assert.That((leases.Held, leases.Begun), Is.EqualTo((1, 1)));

        model.Prompt = "Add a title.";
        await model.SendAsync();
        var queued = model.QueuedMessages.Single();
        Assert.That((queued.SendAt, leases.Held, leases.Begun), Is.EqualTo(((DateTimeOffset?)null, 1, 1)));

        await model.StopAsync();
        await run.WaitAsync(TestLimits.Hang);
        await HeadlessTestHelpers.WaitUntilAsync(() => !model.IsRunning);
        Assert.Multiple(() =>
        {
            Assert.That(model.QueuedMessages, Does.Contain(queued));
            Assert.That(queued.SendAt, Is.Null);
            Assert.That((leases.Held, leases.Begun), Is.EqualTo((0, 1)), "A message waiting for the user holds no lease.");
        });
    }

    [AvaloniaTest]
    public async Task StopTurnsOfProjectsNotLoadedEndsTheLeaseOfAWaitingMessage()
    {
        await using var workspace = new AgentTabTestWorkspace();
        var resetsAt = DateTimeOffset.UtcNow.AddDays(2);
        workspace.Bridge.PlanLimits = [new(100, Week, resetsAt, IsReached: true)];
        LeaseCounter leases = TrackLeases(workspace);
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        model.Prompt = "Tighten the ending";
        await HeadlessTestHelpers.WaitUntilAsync(() => model.UsageNotice is { CanSend: true });
        await model.SendLimitedAsync();
        Assert.That((leases.Held, leases.Begun), Is.EqualTo((1, 1)));

        workspace.ThreadSessions.StopTurnsOfProjectsNotLoaded(_ => false, "left");

        await HeadlessTestHelpers.WaitUntilAsync(() => !model.HasQueuedMessages);
        Assert.Multiple(() =>
        {
            Assert.That(model.Prompt, Is.EqualTo("Tighten the ending"));
            Assert.That((leases.Held, leases.Begun), Is.EqualTo((0, 1)));
        });
    }

    [AvaloniaTest]
    public async Task DisposingTheThreadSessionsEndsTheLeaseOfAWaitingMessage()
    {
        await using var workspace = new AgentTabTestWorkspace();
        var resetsAt = DateTimeOffset.UtcNow.AddDays(2);
        workspace.Bridge.PlanLimits = [new(100, Week, resetsAt, IsReached: true)];
        LeaseCounter leases = TrackLeases(workspace);
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        model.Prompt = "Tighten the ending";
        await HeadlessTestHelpers.WaitUntilAsync(() => model.UsageNotice is { CanSend: true });
        await model.SendLimitedAsync();
        Assert.That((leases.Held, leases.Begun), Is.EqualTo((1, 1)));

        await workspace.ThreadSessions.DisposeAsync();

        Assert.That((leases.Held, leases.Begun), Is.EqualTo((0, 1)));
    }

    // A project holds exactly one lease while one of its threads runs or a message waits for its time, and it is the same
    // lease for as long as either holds.
    [AvaloniaTest]
    public async Task OneLeaseExactlyWhileAThreadRunsOrAMessageWaits()
    {
        const int steps = 100;
        int[] seeds = [1, 2, 3, 4];
        string[] required =
        [
            "schedule", "send", "queue", "remove", "due-idle", "due-running", "send-now", "steer",
            "stop", "complete", "fail", "cancel-schedule", "leave", "delete-thread"
        ];
        var seen = new SortedDictionary<string, int>();
        List<string> lastSteps = [];
        foreach (int seed in seeds)
        {
            await using var workspace = new AgentTabTestWorkspace();
            LeaseCounter leases = TrackLeases(workspace);
            var random = new Random(seed);
            var gates = new ConcurrentDictionary<Guid, TaskCompletionSource>();
            var failing = new ConcurrentDictionary<Guid, bool>();
            workspace.Bridge.Script = (request, ct) =>
                gates.GetOrAdd(request.TurnId, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task.WaitAsync(ct);
            workspace.Bridge.Failure = request => failing.ContainsKey(request.TurnId)
                ? new(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, "failed") : null;
            AgentProjectThreadSessions project = workspace.ThreadSessions.ForProject(workspace.ProjectPath);
            List<Guid> threads = [];

            bool Work() => threads.Any(id => project.Find(id) is { } c
                && (c.IsRunning || c.QueuedMessages.Any(m => m.SendAt is not null)));

            bool IsSettled(Guid id) => project.Find(id) is not { IsRunning: true } c
                || (!c.IsSteering && !c.IsStopping && c.ActiveTurnId is { } turn
                    && gates.TryGetValue(turn, out var gate) && !gate.Task.IsCompleted);

            async Task<Guid> NewThreadAsync() => (await workspace.Runtime.CreateThreadAsync(
                workspace.ProjectPath, workspace.ProviderDescriptors[0], "t", AgentPermissionMode.Auto)).Id;

            for (int i = 0; i < 3; i++)
                threads.Add(await NewThreadAsync());
            var seedSeen = new SortedDictionary<string, int>();
            List<string> history = [];
            for (int step = 1; step <= steps; step++)
            {
                int index = random.Next(threads.Count);
                Guid id = threads[index];
                AgentThreadController controller = project.GetOrCreate(workspace, id);
                AgentQueuedMessage[] queue = [.. controller.QueuedMessages];
                AgentQueuedMessage? any = queue.Length > 0 ? queue[random.Next(queue.Length)] : null;
                bool workBefore = Work();
                int endedBefore = leases.Ended;
                workspace.Bridge.SupportsSteer = random.Next(2) == 0;
                string op = "none";
                switch (random.Next(13))
                {
                    case 0 or 1:
                        op = "schedule";
                        _ = controller.SubmitAsync(QueuedMessage(workspace, DateTimeOffset.UtcNow.AddDays(1)));
                        break;
                    case 2 or 3:
                        op = controller.IsRunning ? "queue" : "send";
                        _ = controller.SubmitAsync(QueuedMessage(workspace, null));
                        break;
                    case 4 when any is not null:
                        op = "remove";
                        controller.RemoveQueuedMessage(any);
                        break;
                    case 5 or 6 when queue.FirstOrDefault(m => m.SendAt is not null) is { } timed:
                        op = controller.IsRunning ? "due-running" : "due-idle";
                        timed.SendAt = DateTimeOffset.UtcNow.AddMinutes(-1);
                        controller.SendScheduled();
                        break;
                    case 7 when any is not null:
                        op = controller.IsRunning ? "steer" : "send-now";
                        _ = controller.SteerAsync(any);
                        break;
                    case 8 when controller.IsRunning:
                        op = "stop";
                        await controller.StopAsync();
                        break;
                    case 9 or 10 when controller.ActiveTurnId is { } turn && gates.TryGetValue(turn, out var gate):
                        bool fails = random.Next(3) == 0;
                        op = fails ? "fail" : "complete";
                        if (fails)
                            failing[turn] = true;
                        gate.TrySetResult();
                        break;
                    case 11:
                        op = "leave";
                        if (random.Next(3) != 0)
                        {
                            op = "cancel-schedule";
                            controller.CancelSchedule();
                            break;
                        }
                        workspace.ThreadSessions.StopTurnsOfProjectsNotLoaded(_ => false, "left");
                        break;
                    case 12:
                        op = "delete-thread";
                        await project.RemoveAsync(id);
                        threads[index] = await NewThreadAsync();
                        break;
                }
                seen[op] = seen.GetValueOrDefault(op) + 1;
                seedSeen[op] = seedSeen.GetValueOrDefault(op) + 1;
                history.Add($"{step}:{op}@{index}");
                string last = string.Join(' ', history.TakeLast(12));
                await HeadlessTestHelpers.WaitUntilAsync(() => !project.IsLeaving && threads.All(IsSettled),
                    message: $"seed {seed}, step {step} did not settle: {last}");
                HeadlessTestHelpers.Settle(3);
                bool workAfter = Work();
                string where = $"seed {seed}, step {step}, last: {last}";
                Assert.That(leases.Held, Is.EqualTo(workAfter ? 1 : 0), where);
                if (workBefore && workAfter)
                    Assert.That(leases.Ended, Is.EqualTo(endedBefore), $"The lease ended and began again: {where}");
            }
            string seedLast = string.Join(' ', history.TakeLast(12));
            lastSteps.Add($"seed {seed}: {seedLast}");
            await workspace.ThreadSessions.DisposeAsync();
            Assert.That(leases.Held, Is.Zero,
                $"seed {seed}, step {steps}, the hub is gone; last: {seedLast}");
            TestContext.Out.WriteLine($"seed {seed}: {steps} steps, begun {leases.Begun}: "
                + string.Join(", ", seedSeen.Select(pair => $"{pair.Key}={pair.Value}")));
        }
        string[] missing = [.. required.Where(kind => !seen.ContainsKey(kind))];
        Assert.That(missing, Is.Empty,
            $"Missing kinds over seeds {string.Join(", ", seeds)} at {steps} steps each: {string.Join(", ", missing)}. "
            + $"Seen: {string.Join(", ", seen.Select(pair => $"{pair.Key}={pair.Value}"))}. Last: {string.Join("; ", lastSteps)}");
    }

    // The turn of the last message of a run reports these limits.
    private static async Task RunAsync(AgentTabTestWorkspace workspace, AgentTabViewModel model, AgentUsageLimit[] limits)
    {
        workspace.Bridge.Script = (request, _) =>
        {
            workspace.Bridge.Emit(new AgentUsageLimitsChanged(request.ThreadId, null, DateTimeOffset.UtcNow, limits));
            return Task.CompletedTask;
        };
        model.Prompt = "Go on";
        await model.SendAsync();
        HeadlessTestHelpers.Render(4);
    }

    private static void LimitTurns(AgentTabTestWorkspace workspace, DateTimeOffset resetsAt)
        => workspace.Bridge.Failure = request =>
        {
            workspace.Bridge.Emit(new AgentUsageLimitsChanged(request.ThreadId, null, DateTimeOffset.UtcNow,
                [new(100, Hours5, resetsAt, IsReached: true), new(48, Week, resetsAt.AddDays(3))]));
            return new(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, "You've hit your usage limit.", AgentDiagnosticKind.RateLimited);
        };

    private static AgentQueuedMessage QueuedMessage(AgentTabTestWorkspace workspace, DateTimeOffset? sendAt)
        => new(workspace.Editor, workspace.ProviderDescriptors[0], "Later", includeSceneContext: false, [], [], null)
        {
            SendAt = sendAt
        };

    private static LeaseCounter TrackLeases(AgentTabTestWorkspace workspace)
    {
        var leases = new LeaseCounter();
        workspace.ThreadSessions.BeginProjectActivity = _ => leases.Begin();
        return leases;
    }

    private sealed class LeaseCounter
    {
        private int _held;
        private int _begun;
        private int _ended;

        public int Held => Volatile.Read(ref _held);
        public int Begun => Volatile.Read(ref _begun);
        public int Ended => Volatile.Read(ref _ended);

        public IDisposable Begin()
        {
            Interlocked.Increment(ref _begun);
            Interlocked.Increment(ref _held);
            return Disposable.Create(() =>
            {
                Interlocked.Decrement(ref _held);
                Interlocked.Increment(ref _ended);
            });
        }
    }

    private static T? Visible<T>(Control root, string name) where T : Control
        => root.GetVisualDescendants().OfType<T>().SingleOrDefault(control => control.Name == name && control.IsEffectivelyVisible);

    private static (AgentTabView View, Window Window) Open(AgentTabViewModel model)
    {
        var view = new AgentTabView { DataContext = model };
        var window = AgentTabViewTests.CreateDockWindow(view, ThemeVariant.Dark, 390, 610);
        window.Show();
        HeadlessTestHelpers.Render(5);
        return (view, window);
    }

    private static void Close(Window window)
    {
        window.Close();
        HeadlessTestHelpers.Settle();
    }

    private static void Click(Control control)
    {
        FrameClock.SkipMotion(TopLevel.GetTopLevel(control)!);
        HeadlessTestHelpers.Click(control, move: true, ticks: 4);
    }

    private static void Capture(Window window, string name)
    {
        FrameClock.SkipMotion(window);
        HeadlessTestHelpers.Render(6);
        HeadlessCapture.SaveIfRequested(window, string.Empty, name);
    }
}
