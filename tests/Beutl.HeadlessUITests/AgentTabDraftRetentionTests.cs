using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

// #6463: what a project that goes elsewhere has not sent comes back in the draft of its thread, whole and once, and next to
// what another window writes there.
[TestFixture]
public sealed class AgentTabDraftRetentionTests
{
    private static readonly TimeSpan s_timeout = TestLimits.Hang;

    [AvaloniaTest]
    [TestCase("rename", false, false)]
    [TestCase("rename", false, true)]
    [TestCase("rename", true, false)]
    [TestCase("rename", true, true)]
    [TestCase("move", false, false)]
    [TestCase("move", true, false)]
    public async Task TheTabWhereTheProjectGoesGetsTheMessages(string departure, bool inFlight, bool loadsFirst)
    {
        await using var workspace = new AgentTabTestWorkspace();
        await WriteProjectAsync(workspace.ProjectPath);
        using var stopped = new Gate();
        var (model, id, run) = await RunWithQueuedMessageAsync(workspace, stopped.Task, inFlight);
        model.Dispose();
        var left = workspace.ThreadSessions.ForProject(workspace.ProjectPath);
        await using var second = workspace.OpenSecondWindow();
        AgentTabTestWorkspace window = departure == "rename" ? workspace : second;
        string path = departure == "rename" ? Rename(workspace.ProjectPath) : workspace.ProjectPath;

        using var there = new AgentTabViewModel(window, workspace.Editor, path);
        if (loadsFirst)
            await there.InitializeAsync().WaitAsync(s_timeout);
        workspace.ThreadSessions.StopTurnsOfProjectsNotLoaded(loaded => departure == "rename" && loaded == path, departure);
        await there.InitializeAsync().WaitAsync(s_timeout);
        await HeadlessTestHelpers.WaitUntilAsync(() => there.Prompt == "queued",
            message: "The queued message did not come while the old turn was still stopping.");

        stopped.Release();
        await run.WaitAsync(s_timeout);
        await HeadlessTestHelpers.WaitUntilAsync(() => !left.IsLeaving);
        string expected = inFlight ? "running\n\nqueued" : "queued";
        Assert.That(there.Prompt, Is.EqualTo(expected));

        there.Prompt = expected + " next";
        there.Dispose();
        await window.ThreadSessions.DisposeAsync();
        Assert.That((await SavedDraftAsync(workspace, path, id))?.Prompt, Is.EqualTo(expected + " next"));
    }

    // With every preset set up, no tab looks for the ones that are not, which takes most of the time of a case.
    private static AgentTabTestWorkspace CombinationWorkspace() => new()
    {
        ProviderDescriptors =
            [
                AgentProviderDescriptor.Codex with { Command = Environment.ProcessPath! },
                .. AgentProviderPresets.All.Select(preset => preset.ToDescriptor() with { Command = Environment.ProcessPath! })
            ]
    };

    [AvaloniaTest]
    [TestCase("newer")]
    [TestCase(null)]
    public async Task AFailedSaveCannotHideALaterSave(string? newer)
    {
        await using var workspace = CombinationWorkspace();
        var project = workspace.ThreadSessions.ForProject(workspace.ProjectPath);
        Guid id = Guid.NewGuid();
        string key = AgentDraftStore.Key(id);
        await project.SaveDraftByKeyAsync(key, new("old", []));
        string path = Directory.GetFiles(workspace.Root, "drafts.json", SearchOption.AllDirectories).Single();
        var file = await workspace.SavePastedTextAsync("keep", default);
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await Assert.ThrowsAsync<IOException>(() => project.SaveDraftByKeyAsync(key, new("unsaved", [file])));
        workspace.ThreadSessions.StopTurnsOfProjectsNotLoaded(_ => false, "left");
        await HeadlessTestHelpers.WaitUntilAsync(() => !project.IsLeaving);

        var store = new AgentDraftStore(workspace.Root);
        await store.SeedHistoryAsync(workspace.ProjectPath, id, ["history"]);
        Assert.That((await project.LoadDraftByKeyAsync(key, default)).Draft?.Prompt, Is.EqualTo("unsaved"));
        await store.SaveByKeyAsync(workspace.ProjectPath, key, newer == null ? null : new(newer, []));
        Assert.That((await project.LoadDraftByKeyAsync(key, default)).Draft?.Prompt, Is.EqualTo(newer));
        Assert.That(project.DraftsList(file.Path), Is.True);
    }

    [AvaloniaTest]
    [TestCase("scheduled")]
    [TestCase("running")]
    [TestCase("inFlight")]
    [TestCase("blockedLeaving")]
    public async Task AFailedSaveIsTheBaseOfTheRecovery(string hold)
    {
        await using var workspace = CombinationWorkspace();
        using var stopped = new Gate();
        AgentTabViewModel model;
        Guid id;
        Task run = Task.CompletedTask;
        if (hold is "running" or "inFlight" or "blockedLeaving")
        {
            (model, id, run) = await RunWithQueuedMessageAsync(workspace, stopped.Task, hold == "inFlight");
        }
        else
        {
            model = workspace.CreateWorkspace(workspace.Editor);
            await model.InitializeAsync();
            model.Prompt = "begin";
            await model.SendAsync();
            id = model.SelectedThread!.Id;
            await model.Controller!.SubmitAsync(Scheduled(Message(workspace, "queued")));
        }
        var left = workspace.ThreadSessions.ForProject(workspace.ProjectPath);
        model.Prompt = "old";
        await SaveNow(model);
        await PendingWrites(left);
        Assert.That((await SavedDraftAsync(workspace, workspace.ProjectPath, id))?.Prompt, Is.EqualTo("old"), hold);
        const string typed = "old, and what the user typed last";
        if (hold == "blockedLeaving")
        {
            using (Block(DraftsFile(workspace)))
            {
                model.Prompt = typed;
                model.Dispose();
                workspace.ThreadSessions.StopTurnsOfProjectsNotLoaded(_ => false, "closed");
                await PendingWrites(left);
            }
        }
        else
        {
            using (Block(DraftsFile(workspace)))
            {
                model.Prompt = typed;
                model.Dispose();
                await PendingWrites(left);
            }
            workspace.ThreadSessions.StopTurnsOfProjectsNotLoaded(_ => false, "closed");
        }
        stopped.Release();
        await run.WaitAsync(s_timeout);
        await HeadlessTestHelpers.WaitUntilAsync(() => !left.IsLeaving);
        using var back = workspace.CreateWorkspace(workspace.Editor);
        await back.InitializeAsync().WaitAsync(s_timeout);
        string expected = (hold == "inFlight" ? "running\n\n" : "") + "queued\n\n" + typed;
        Assert.That(back.Prompt, Is.EqualTo(expected), hold);
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task AnOpenComposerKeepsItsFailedTextWhenRecoveryJoins(bool fails)
    {
        await using var workspace = CombinationWorkspace();
        using var stopped = new Gate();
        var (model, id, run) = await RunWithQueuedMessageAsync(workspace, stopped.Task, true);
        model.Dispose();
        var left = workspace.ThreadSessions.ForProject(workspace.ProjectPath);
        workspace.ThreadSessions.StopTurnsOfProjectsNotLoaded(_ => false, "moved");
        await using var second = workspace.OpenSecondWindow();
        using var there = second.CreateWorkspace(workspace.Editor);
        await there.InitializeAsync().WaitAsync(s_timeout);
        Assert.That(there.Prompt, Is.EqualTo("queued"));
        using (fails ? Block(DraftsFile(workspace)) : null)
        {
            there.Prompt = "queued, and what the user typed last";
            await SaveNow(there);
        }
        stopped.Release();
        await run.WaitAsync(s_timeout);
        await HeadlessTestHelpers.WaitUntilAsync(() => !left.IsLeaving);
        string expected = "running\n\nqueued, and what the user typed last";
        Assert.That(there.Prompt, Is.EqualTo(expected), $"fails={fails}");
        Assert.That((await SavedDraftAsync(workspace, workspace.ProjectPath, id))?.Prompt, Is.EqualTo(expected), $"fails={fails}");
    }

    [AvaloniaTest]
    [TestCase("send")]
    [TestCase("clear")]
    public async Task AnEmptyFailedSaveStaysClearedDuringRecovery(string how)
    {
        await using var workspace = CombinationWorkspace();
        using var stopped = new Gate();
        var (model, id, run) = await RunWithQueuedMessageAsync(workspace, stopped.Task, false);
        var left = workspace.ThreadSessions.ForProject(workspace.ProjectPath);
        model.Prompt = "second";
        await SaveNow(model);
        await PendingWrites(left);
        using (Block(DraftsFile(workspace)))
        {
            if (how == "send")
                await model.SendAsync();
            else
                model.Prompt = null;
            model.Dispose();
            await PendingWrites(left);
        }
        workspace.ThreadSessions.StopTurnsOfProjectsNotLoaded(_ => false, "closed");
        stopped.Release();
        await run.WaitAsync(s_timeout);
        await HeadlessTestHelpers.WaitUntilAsync(() => !left.IsLeaving);
        using var back = workspace.CreateWorkspace(workspace.Editor);
        await back.InitializeAsync().WaitAsync(s_timeout);
        string all = (back.Prompt ?? "") + string.Join(' ', back.QueuedMessages.Select(message => message.Text));
        Assert.That(CountOf(all, "second"), Is.EqualTo(how == "send" ? 1 : 0), how);
    }

    [AvaloniaTest]
    [TestCase("lock")]
    [TestCase("file")]
    public async Task ASaveThatFailsBeforeTheLockIsSuperseded(string where)
    {
        await using var workspace = CombinationWorkspace();
        var project = workspace.ThreadSessions.ForProject(workspace.ProjectPath);
        Guid id = Guid.NewGuid();
        string key = AgentDraftStore.Key(id);
        await project.SaveDraftByKeyAsync(key, new("old", []));
        string lockFile = Path.Combine(Path.GetDirectoryName(DraftsFile(workspace))!, ".lock");
        if (where == "lock")
        {
            File.SetAttributes(lockFile, FileAttributes.ReadOnly);
            try
            {
                await Assert.CatchAsync(() => project.SaveDraftByKeyAsync(key, new("unsaved", [])));
            }
            finally
            {
                File.SetAttributes(lockFile, FileAttributes.Normal);
            }
        }
        else
        {
            using (Block(DraftsFile(workspace)))
                await Assert.CatchAsync(() => project.SaveDraftByKeyAsync(key, new("unsaved", [])));
        }
        workspace.ThreadSessions.StopTurnsOfProjectsNotLoaded(_ => false, "moved");
        await HeadlessTestHelpers.WaitUntilAsync(() => !project.IsLeaving);
        await using (var second = workspace.OpenSecondWindow())
            await second.ThreadSessions.ForProject(workspace.ProjectPath).SaveDraftByKeyAsync(key, new("newer", []));
        Assert.That((await project.LoadDraftByKeyAsync(key, default)).Draft?.Prompt, Is.EqualTo("newer"), where);
    }

    [AvaloniaTest]
    public async Task ARecoveryWaitsForItsSecondSaveBeforeQuit()
        => await VerifyRecoveryWaitsForItsSecondSaveAsync();

    [AvaloniaTest]
    [TestCase("old", false, false, true)]
    [TestCase("failed", false, false, false)]
    [TestCase("old", true, true, true)]
    [TestCase("failed", true, false, true)]
    [TestCase("old", false, true, false)]
    [TestCase("old", false, false, false)]
    [TestCase("failed", false, true, true)]
    [TestCase("failed", true, true, false)]
    [TestCase("empty", false, false, true)]
    [TestCase("empty", false, true, false)]
    [TestCase("empty", true, true, true)]
    public async Task ReturnBeforeStop(string source, bool clear, bool rename, bool reopen)
        => await VerifyReturnBeforeStopAsync(source, clear, rename, reopen);

    private static async Task VerifyReturnBeforeStopAsync(
        string source, bool clear, bool rename, bool reopen, string? combination = null)
    {
        string label = $"source={source}, clear={clear}, rename={rename}, reopen={reopen}"
            + (combination is null ? "" : $", {combination}");
        await using var workspace = CombinationWorkspace();
        await WriteProjectAsync(workspace.ProjectPath);
        using var stopped = new Gate();
        var (model, id, run) = await RunWithQueuedMessageAsync(workspace, stopped.Task, true);
        var left = workspace.ThreadSessions.ForProject(workspace.ProjectPath);
        string key = AgentDraftStore.Key(id);
        model.Controller!.RemoveQueuedMessage(model.QueuedMessages.Single());
        model.Dispose();
        await left.SaveDraftByKeyAsync(key, new("old", []));
        AgentAttachedFile? fileToKeep = null;
        if (source == "empty")
            await left.SaveDraftByKeyAsync(key, null);
        if (source == "failed")
        {
            fileToKeep = await workspace.SavePastedTextAsync("keep", default);
            string file = Directory.GetFiles(workspace.Root, "drafts.json", SearchOption.AllDirectories).Single();
            using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                await Assert.ThrowsAsync<IOException>(() => left.SaveDraftByKeyAsync(key, new("unsaved", [fileToKeep])));
        }
        string path = rename ? Rename(workspace.ProjectPath) : workspace.ProjectPath;
        workspace.ThreadSessions.StopTurnsOfProjectsNotLoaded(_ => false, "moved");
        await using (var second = workspace.OpenSecondWindow())
        {
            using var there = new AgentTabViewModel(rename ? workspace : second, workspace.Editor, path);
            await there.InitializeAsync().WaitAsync(s_timeout);
            there.Prompt = clear ? null : "newer";
        }
        if (rename)
        {
            var renamed = workspace.ThreadSessions.ForProject(path);
            workspace.ThreadSessions.StopTurnsOfProjectsNotLoaded(_ => false, "renamed back");
            await HeadlessTestHelpers.WaitUntilAsync(() => !renamed.IsLeaving, message: label);
            File.Move(path, workspace.ProjectPath);
        }
        Assert.That((await SavedDraftAsync(workspace, workspace.ProjectPath, id))?.Prompt,
            Is.EqualTo(clear ? null : "newer"), label);
        // Another tab of this project can attach an editor without ever loading this thread.
        if (!reopen)
            left.AttachEditor(workspace.Editor);
        using var back = reopen ? workspace.CreateWorkspace(workspace.Editor) : null;
        Task loading = back?.InitializeAsync() ?? Task.CompletedTask;
        stopped.Release();
        await run.WaitAsync(s_timeout);
        await loading.WaitAsync(s_timeout);
        await HeadlessTestHelpers.WaitUntilAsync(() => !left.IsLeaving, message: label);
        string expected = clear ? "running" : "running\n\nnewer";
        Assert.That((await SavedDraftAsync(workspace, workspace.ProjectPath, id))?.Prompt, Is.EqualTo(expected), label);
        if (!reopen)
            left.DetachEditor(workspace.Editor);
        if (back != null)
            Assert.That(back.Prompt, Is.EqualTo(expected), label);
        if (fileToKeep != null)
            Assert.That(left.DraftsList(fileToKeep.Path), Is.True, label);
    }

    [AvaloniaTest]
    [TestCase(0, true, false)]
    [TestCase(0, false, true)]
    [TestCase(1, true, true)]
    [TestCase(1, false, false)]
    [TestCase(2, true, false)]
    [TestCase(2, false, true)]
    public async Task SteerDuringDeparture(int position, bool accepted, bool quitBetweenWrites)
        => await VerifySteerDuringDepartureAsync(position, accepted, quitBetweenWrites);

    private static async Task VerifySteerDuringDepartureAsync(
        int position, bool accepted, bool quitBetweenWrites, string? combination = null)
    {
        string label = $"position={position}, accepted={accepted}, quit between writes={quitBetweenWrites}"
            + (combination is null ? "" : $", {combination}");
        await using var workspace = CombinationWorkspace();
        using var stopped = new Gate();
        using var steering = new Gate();
        var (model, id, run) = await RunWithQueuedMessageAsync(workspace, stopped.Task, false);
        model.Prompt = "middle";
        await model.SendAsync();
        model.Prompt = "last";
        await model.SendAsync();
        workspace.Bridge.SupportsSteer = accepted;
        workspace.Bridge.BeforeSteer = steering.Task;
        string[] original = [.. model.QueuedMessages.Select(message => message.Text)];
        Task steer = model.PromoteQueuedMessageAsync(model.QueuedMessages[position]);
        var controller = model.Controller!;
        model.Dispose();
        workspace.ThreadSessions.StopTurnsOfProjectsNotLoaded(_ => false, "moved");
        await HeadlessTestHelpers.WaitUntilAsync(() => controller.QueuedMessages.Count == 1, message: label);
        var project = workspace.ThreadSessions.ForProject(workspace.ProjectPath);
        Task quit = quitBetweenWrites ? workspace.ThreadSessions.DisposeAsync().AsTask()
            : HeadlessTestHelpers.WaitUntilAsync(() => !project.IsLeaving, message: label);
        steering.Release();
        await steer.WaitAsync(s_timeout);
        stopped.Release();
        await run.WaitAsync(s_timeout);
        await quit.WaitAsync(s_timeout);
        var draft = await SavedDraftAsync(workspace, workspace.ProjectPath, id);
        Assert.That(draft?.Prompt?.Split("\n\n"), Is.EqualTo(original.Where((_, i) => !accepted || i != position)), label);
    }

    [AvaloniaTest]
    [TestCase(false, "old draft")]
    [TestCase(false, "")]
    [TestCase(true, "old draft")]
    [TestCase(true, "")]
    public async Task WhatAnotherWindowWritesWhileTheTurnStopsStays(bool inFlight, string draft)
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var stopped = new Gate();
        var (model, id, run) = await RunWithQueuedMessageAsync(workspace, stopped.Task, inFlight);
        model.Prompt = "editing";
        model.Prompt = draft;
        model.Dispose();
        var left = workspace.ThreadSessions.ForProject(workspace.ProjectPath);
        workspace.ThreadSessions.StopTurnsOfProjectsNotLoaded(_ => false, "moved");
        await using var second = workspace.OpenSecondWindow();
        using var there = second.CreateWorkspace(workspace.Editor);
        await there.InitializeAsync().WaitAsync(s_timeout);
        there.Prompt = "newer draft of window 2";
        await WaitUntilSavedAsync(workspace, workspace.ProjectPath, id, "newer draft of window 2");

        stopped.Release();
        await run.WaitAsync(s_timeout);
        await HeadlessTestHelpers.WaitUntilAsync(() => !left.IsLeaving);

        string expected = inFlight ? "running\n\nnewer draft of window 2" : "newer draft of window 2";
        Assert.That(there.Prompt, Is.EqualTo(expected));
        there.Dispose();
        await second.ThreadSessions.DisposeAsync();
        Assert.That((await SavedDraftAsync(workspace, workspace.ProjectPath, id))?.Prompt, Is.EqualTo(expected));
    }

    // The agent takes the message after the project has left: its own of the turn, or one being steered.
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task AMessageThatTheAgentStillTakesIsNotBroughtBack(bool steered)
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var taken = new Gate();
        using var stopped = new Gate();
        bool reached = false;
        if (!steered)
        {
            workspace.Bridge.BeforeUserMessage = (request, _) =>
            {
                reached |= request.Text == "running";
                return request.Text == "running" ? taken.Task : Task.CompletedTask;
            };
        }
        else
        {
            workspace.Bridge.Script = UntilStopped("running", stopped.Task, () => reached = true);
        }

        var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        model.Prompt = "running";
        Task run = model.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => reached && (!steered || model.Timeline.OfType<AgentUserItem>().Any()));
        model.Prompt = "queued";
        await model.SendAsync();
        Guid id = model.SelectedThread!.Id;
        Task steer = Task.CompletedTask;
        if (steered)
        {
            workspace.Bridge.BeforeSteer = taken.Task;
            steer = model.PromoteQueuedMessageAsync(model.QueuedMessages.Single());
        }
        model.Dispose();
        var left = workspace.ThreadSessions.ForProject(workspace.ProjectPath);
        workspace.ThreadSessions.StopTurnsOfProjectsNotLoaded(_ => false, "moved");

        taken.Release();
        stopped.Release();
        await steer.WaitAsync(s_timeout);
        await run.WaitAsync(s_timeout);
        await HeadlessTestHelpers.WaitUntilAsync(() => !left.IsLeaving);
        await workspace.ThreadSessions.DisposeAsync();

        var timeline = await workspace.Runtime.LoadTimelineAsync(workspace.ProjectPath, id);
        var draft = await SavedDraftAsync(workspace, workspace.ProjectPath, id);
        Assert.Multiple(() =>
        {
            Assert.That(timeline.OfType<AgentUserMessage>().Select(message => message.Text),
                Is.EqualTo(steered ? new[] { "running", "queued" } : ["running"]));
            Assert.That(draft?.Prompt, steered ? Is.Null : Is.EqualTo("queued"));
        });
    }

    // The old name leaves while the tab of the new name puts the draft into its composer, which does not take changes yet.
    [AvaloniaTest]
    public async Task ATabThatRestoresTheDraftWhileTheMessagesGoBackReadsItAgain()
    {
        await using var workspace = new AgentTabTestWorkspace();
        await WriteProjectAsync(workspace.ProjectPath);
        AgentThreadController controller;
        using (var model = workspace.CreateWorkspace(workspace.Editor))
        {
            await model.InitializeAsync();
            model.Prompt = "begin";
            await model.SendAsync();
            controller = model.Controller!;
            await controller.SubmitAsync(Scheduled(Message(workspace, "queued")));
            model.Prompt = "typed";
        }
        string renamed = Rename(workspace.ProjectPath);
        using var there = new AgentTabViewModel(workspace, workspace.Editor, renamed);
        bool left = false;
        there.PropertyChanged += (_, args) =>
        {
            if (left || args.PropertyName != nameof(AgentTabViewModel.Prompt) || there.Prompt != "typed")
                return;
            left = true;
            workspace.ThreadSessions.StopTurnsOfProjectsNotLoaded(loaded => loaded == renamed, "renamed");
            // The messages are written and handed out before the composer is done.
            Assert.That(SpinWait.SpinUntil(() =>
            {
                Dispatcher.UIThread.RunJobs();
                return controller.QueuedMessages.Count == 0;
            }, s_timeout), Is.True);
        };

        await there.InitializeAsync().WaitAsync(s_timeout);

        Assert.That(left, Is.True);
        Assert.That(there.Prompt, Is.EqualTo("queued\n\ntyped"));
    }

    [AvaloniaTest]
    public async Task EqualTokensForOtherTargetsGetOtherNames()
    {
        await using var workspace = new AgentTabTestWorkspace();
        Guid id;
        using (var model = workspace.CreateWorkspace(workspace.Editor))
        {
            await model.InitializeAsync();
            model.Prompt = "begin";
            await model.SendAsync();
            id = model.SelectedThread!.Id;
            await model.Controller!.SubmitAsync(Scheduled(Message(workspace, "Make @Title red", [Element("first")])));
            // As the composer names two elements called Title within one message.
            await model.Controller!.SubmitAsync(Scheduled(Message(workspace, "Swap @title and @Title-2.",
                [Element("second", "@title"), Element("fourth", "@Title-2")])));
            await model.Controller!.SubmitAsync(Scheduled(Message(workspace, "Recolor @Title", [Element("first")])));
            await workspace.ThreadSessions.ForProject(workspace.ProjectPath).SaveDraftByKeyAsync(
                AgentDraftStore.Key(id), new("Inspect @Title", [], true, [Element("third")]));
        }
        var project = workspace.ThreadSessions.ForProject(workspace.ProjectPath);
        workspace.ThreadSessions.StopTurnsOfProjectsNotLoaded(_ => false, "left");
        await HeadlessTestHelpers.WaitUntilAsync(() => !project.IsLeaving);

        using var reopened = workspace.CreateWorkspace(workspace.Editor);
        await reopened.InitializeAsync().WaitAsync(s_timeout);
        Assert.That(reopened.Prompt, Is.EqualTo(
            "Make @Title red\n\nSwap @title-2 and @Title-2-2.\n\nRecolor @Title\n\nInspect @Title-3"));
        AgentTurnRequest? sent = null;
        workspace.Bridge.Script = (request, _) =>
        {
            sent = request;
            return Task.CompletedTask;
        };
        await reopened.SendAsync().WaitAsync(s_timeout);

        Assert.That(sent!.Mentions!.Select(mention => (mention.Token, mention.ElementId)), Is.EqualTo(new[]
        {
            ("@Title", "first"), ("@title-2", "second"), ("@Title-2-2", "fourth"), ("@Title-3", "third")
        }));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task AMessageOfOnlyNotesBringsNoTextOfItsOwn(bool withTypedText)
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        model.Prompt = "begin";
        await model.SendAsync();
        var note = new AgentReviewNote(Guid.NewGuid(), 1, "Too dark");
        await model.Controller!.SubmitAsync(Scheduled(Message(workspace, AgentReviewNoteItem.TextOf(1), notes: [note])));
        if (withTypedText)
            model.Prompt = "typed";

        workspace.ThreadSessions.StopTurnsOfProjectsNotLoaded(_ => false, "left");
        await HeadlessTestHelpers.WaitUntilAsync(() => !model.HasQueuedMessages);

        Assert.Multiple(() =>
        {
            Assert.That(model.Notes.Select(item => item.Note), Is.EqualTo(new[] { note }));
            Assert.That(model.Prompt, withTypedText ? Is.EqualTo("typed") : Is.Null.Or.Empty);
        });
    }

    [AvaloniaTest]
    public async Task AThreadWhoseQueueWentIntoItsDraftIsReadAgainWhenItComesBack()
    {
        await using var workspace = new AgentTabTestWorkspace();
        Guid id;
        using (var model = workspace.CreateWorkspace(workspace.Editor))
        {
            await model.InitializeAsync();
            model.Prompt = "window 1";
            await model.SendAsync();
            id = model.SelectedThread!.Id;
            await model.Controller!.SubmitAsync(Scheduled(Message(workspace, "queued")));
        }
        var project = workspace.ThreadSessions.ForProject(workspace.ProjectPath);
        workspace.ThreadSessions.StopTurnsOfProjectsNotLoaded(_ => false, "moved");
        await HeadlessTestHelpers.WaitUntilAsync(() => !project.IsLeaving);
        Assert.That(project.Find(id), Is.Null, "A thread with nothing left to do is released.");

        await using (var second = workspace.OpenSecondWindow())
        {
            var there = second.ThreadSessions.ForProject(workspace.ProjectPath).GetOrCreate(second, id);
            await there.SubmitAsync(Message(workspace, "window 2"));
        }

        using var reopened = workspace.CreateWorkspace(workspace.Editor);
        await reopened.InitializeAsync().WaitAsync(s_timeout);
        Assert.That(reopened.Timeline.OfType<AgentUserItem>().Select(item => item.Text),
            Is.EqualTo(new[] { "window 1", "window 2" }));
    }

    // Every message that was not sent is in its thread or its draft exactly once, what another window writes stays, and
    // each mention keeps its target, whatever holds the message, however the project goes, whenever the turn ends, what the
    // new place does meanwhile and what goes back.
    [AvaloniaTest]
    public async Task NothingIsLostOrRepeatedWhenAProjectGoesElsewhere()
    {
        string[] holds = ["running", "stopped", "failed", "scheduled", "inFlight"];
        string[] departures = ["quit", "close", "rename", "move"];
        string[] meanwhiles = ["nothing", "writes", "clears"];
        string[] payloads = ["plain", "mentions", "notes", "draft"];
        // Every combination of what holds the message, how the project goes and when the turn ends, twice. The other two
        // vary by the index, so that every pair of choices occurs.
        int cell = 0;
        foreach (string hold in holds)
        {
            foreach (string departure in departures)
            {
                // A turn that failed has ended before the project goes.
                foreach (bool endsLate in hold == "failed" ? new[] { false } : [false, true])
                {
                    for (int pass = 0; pass < 2; pass++)
                    {
                        await VerifyDepartureAsync(hold, departure, endsLate, meanwhiles[(cell + pass) % 3],
                            payloads[(2 * cell + pass + cell / 3 + 3 * (cell / 12)) % 4]);
                    }
                    cell++;
                }
            }
        }

        // No immediate batch, a project returned to before the stop completes or renamed back, a cleared draft, a
        // destination that leaves after its edit or clear, and source saves that succeeded, failed or were cleared.
        (string Source, bool Clear, bool Rename, bool Reopen)[] returns =
        [
            ("old", false, false, true),
            ("failed", false, false, false),
            ("old", true, true, true),
            ("failed", true, false, true),
            ("old", false, true, false),
            ("old", false, false, false),
            ("failed", false, true, true),
            ("failed", true, true, false),
            ("empty", false, false, true),
            ("empty", false, true, false),
            ("empty", true, true, true),
        ];
        foreach (var (source, clear, rename, reopen) in returns)
            await VerifyReturnBeforeStopAsync(source, clear, rename, reopen, "return before stop");
        // Accepted and declined steering at each queue position, with and without a quit between the two writes.
        (int Position, bool Accepted, bool QuitBetween)[] steers =
        [
            (0, true, false),
            (0, false, true),
            (1, true, true),
            (1, false, false),
            (2, true, false),
            (2, false, true),
        ];
        foreach (var (position, accepted, quitBetween) in steers)
            await VerifySteerDuringDepartureAsync(position, accepted, quitBetween, "steer during departure");
        // A failed save with nothing newer after it: what failed, where it failed, how it failed, and whether a later
        // save elsewhere supersedes it, in pairs.
        (string What, string Where, string How, bool Later)[] failedSaves =
        [
            ("text", "leaving", "file", false),
            ("text", "destination", "lock", true),
            ("clear", "leaving", "lock", false),
            ("clear", "destination", "file", true),
            ("sendClear", "leaving", "file", true),
            ("sendClear", "destination", "lock", false),
        ];
        foreach (var (what, where, how, later) in failedSaves)
            await VerifyFailedSaveGroupAsync(what, where, how, later, "failed save");
        // An edit between the write of the messages and the end of the recovery, followed by a quit.
        await VerifyRecoveryWaitsForItsSecondSaveAsync("edit during recovery before quit");
    }

    private static async Task VerifyFailedSaveGroupAsync(
        string what, string where, string how, bool laterSave, string? combination = null)
    {
        string label = $"what={what}, where={where}, how={how}, later={laterSave}"
            + (combination is null ? "" : $", {combination}");
        await using var workspace = CombinationWorkspace();
        using var stopped = new Gate();
        if (where == "leaving")
        {
            var (model, id, run) = await RunWithQueuedMessageAsync(workspace, stopped.Task, false);
            var left = workspace.ThreadSessions.ForProject(workspace.ProjectPath);
            model.Prompt = "old";
            await SaveNow(model);
            await PendingWrites(left);
            if (what == "sendClear")
            {
                model.Prompt = "second";
                await SaveNow(model);
                await PendingWrites(left);
            }
            string drafts = DraftsFile(workspace);
            string lockFile = Path.Combine(Path.GetDirectoryName(drafts)!, ".lock");
            await WithSaveFailureAsync(how, drafts, lockFile, async () =>
            {
                if (what == "text")
                    model.Prompt = "old, and what the user typed last";
                else if (what == "clear")
                    model.Prompt = null;
                else
                    await model.SendAsync();
                model.Dispose();
                await PendingWrites(left);
            });
            if (laterSave)
                await SaveNewerAsync(workspace, id);
            workspace.ThreadSessions.StopTurnsOfProjectsNotLoaded(_ => false, "moved");
            stopped.Release();
            await run.WaitAsync(s_timeout);
            await HeadlessTestHelpers.WaitUntilAsync(() => !left.IsLeaving, message: label);
            string expected = laterSave ? what switch
            {
                "text" => "queued\n\nnewer",
                "clear" => "queued\n\nnewer",
                _ => "queued\n\nsecond\n\nnewer"
            } : what switch
            {
                "text" => "queued\n\nold, and what the user typed last",
                "clear" => "queued",
                _ => "queued\n\nsecond"
            };
            using var back = workspace.CreateWorkspace(workspace.Editor);
            await back.InitializeAsync().WaitAsync(s_timeout);
            Assert.That(back.Prompt, Is.EqualTo(expected), label);
            Assert.That((await SavedDraftAsync(workspace, workspace.ProjectPath, id))?.Prompt, Is.EqualTo(expected), label);
        }
        else
        {
            var (model, id, run) = await RunWithQueuedMessageAsync(workspace, stopped.Task, true);
            model.Dispose();
            var left = workspace.ThreadSessions.ForProject(workspace.ProjectPath);
            workspace.ThreadSessions.StopTurnsOfProjectsNotLoaded(_ => false, "moved");
            await using var second = workspace.OpenSecondWindow();
            using var there = second.CreateWorkspace(workspace.Editor);
            await there.InitializeAsync().WaitAsync(s_timeout);
            Assert.That(there.Prompt, Is.EqualTo("queued"), label);
            var secondProject = second.ThreadSessions.ForProject(workspace.ProjectPath);
            if (what == "sendClear")
            {
                there.Prompt = "second";
                await SaveNow(there);
                await PendingWrites(secondProject);
            }
            string drafts = DraftsFile(workspace);
            string lockFile = Path.Combine(Path.GetDirectoryName(drafts)!, ".lock");
            await WithSaveFailureAsync(how, drafts, lockFile, async () =>
            {
                if (what == "text")
                    there.Prompt = "queued, and what the user typed last";
                else if (what == "clear")
                    there.Prompt = null;
                else
                    await there.SendAsync();
                await SaveNow(there);
                await PendingWrites(secondProject);
            });
            if (laterSave)
                await SaveNewerAsync(workspace, id);
            stopped.Release();
            await run.WaitAsync(s_timeout);
            await HeadlessTestHelpers.WaitUntilAsync(() => !left.IsLeaving, message: label);
            string expected = laterSave ? "running\n\nnewer" : what switch
            {
                "text" => "running\n\nqueued, and what the user typed last",
                "clear" => "running",
                _ => "running"
            };
            Assert.That(there.Prompt, Is.EqualTo(expected), label);
            Assert.That((await SavedDraftAsync(workspace, workspace.ProjectPath, id))?.Prompt, Is.EqualTo(expected), label);
            there.Dispose();
            await second.ThreadSessions.DisposeAsync();
        }
    }

    private static async Task VerifyRecoveryWaitsForItsSecondSaveAsync(string? combination = null)
    {
        const string label = "edit during recovery before quit";
        await using var workspace = CombinationWorkspace();
        await WriteProjectAsync(workspace.ProjectPath);
        var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        model.Prompt = "begin";
        await model.SendAsync();
        Guid id = model.SelectedThread!.Id;
        await model.PasteTextAsync("keep");
        string attachment = model.Attachments.Single().Path;
        model.Prompt = "queued";
        await SubmitAsync(model, false, DateTimeOffset.UtcNow.AddDays(1));
        model.Dispose();
        var before = workspace.ThreadSessions.ForProject(workspace.ProjectPath);
        await PendingWrites(before);
        string renamed = workspace.ProjectPath + ".renamed";
        File.Move(workspace.ProjectPath, renamed);
        var there = new AgentTabViewModel(workspace, workspace.Editor, renamed);
        await there.InitializeAsync().WaitAsync(s_timeout);
        there.Prompt = "typed";
        await SaveNow(there);
        var after = workspace.ThreadSessions.ForProject(renamed);
        string drafts = DraftsFile(workspace);
        string lockFile = Path.Combine(Path.GetDirectoryName(drafts)!, ".lock");
        workspace.ThreadSessions.StopTurnsOfProjectsNotLoaded(loaded => loaded == renamed, "renamed");
        Assert.That(SpinWait.SpinUntil(() => PendingWrites(before).IsCompleted, s_timeout), Is.True,
            $"The messages were not written. {label} {combination}");
        there.Prompt = "typed more";
        there.Dispose();
        Task quit = workspace.ThreadSessions.DisposeAsync().AsTask();
        Assert.That(SpinWait.SpinUntil(() => PendingWrites(after).IsCompleted, s_timeout), Is.True,
            $"The text of the new name was not written. {label} {combination}");
        using (new FileStream(lockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await HeadlessTestHelpers.WaitUntilAsync(() => !PendingWrites(after).IsCompleted,
                message: $"The second save never began. {label} {combination}");
            Assert.That(before.IsLeaving, Is.True, $"The leaving project must wait for the second save. {label} {combination}");
            Assert.That(quit.IsCompleted, Is.False, $"The quit must wait for the second save. {label} {combination}");
        }
        await quit.WaitAsync(s_timeout);
        await PendingWrites(after).WaitAsync(s_timeout);
        var draft = await SavedDraftAsync(workspace, renamed, id);
        Assert.That(draft?.Prompt, Is.EqualTo("queued\n\ntyped more"), label);
        Assert.That(draft?.GetFilePaths().Contains(attachment, AgentThreadSessionHub.PathComparer), Is.True, label);
        Assert.That(File.Exists(attachment), Is.True, label);
    }

    private static async Task WithSaveFailureAsync(string how, string drafts, string lockFile, Func<Task> action)
    {
        if (how == "lock")
        {
            File.SetAttributes(lockFile, FileAttributes.ReadOnly);
            try
            {
                await action();
            }
            finally
            {
                File.SetAttributes(lockFile, FileAttributes.Normal);
            }
        }
        else
        {
            using (Block(drafts))
                await action();
        }
    }

    private static Task SaveNewerAsync(AgentTabTestWorkspace workspace, Guid id)
        => new AgentDraftStore(workspace.Root).SaveByKeyAsync(
            workspace.ProjectPath, AgentDraftStore.Key(id), new("newer", []));

    private static async Task VerifyDepartureAsync(string hold, string departure, bool endsLate, string meanwhile, string payload)
    {
        string combination = $"hold={hold}, departure={departure}, turn ends {(endsLate ? "late" : "at once")}, "
            + $"meanwhile={meanwhile}, payload={payload}";
        await using var workspace = CombinationWorkspace();
        await using var second = workspace.OpenSecondWindow();
        await WriteProjectAsync(workspace.ProjectPath);
        using var stopped = new Gate();
        if (!endsLate)
            stopped.Release();
        using var failing = new Gate();
        // A message that waits for its time needs no running turn, unless the turn is to end late.
        bool runs = hold != "scheduled" || endsLate;
        bool reached = false;
        var slow = UntilStopped("first", stopped.Task, () => reached = true);
        if (hold == "inFlight")
        {
            workspace.Bridge.BeforeUserMessage = slow;
        }
        else if (hold == "failed")
        {
            workspace.Bridge.Script = (request, ct) =>
            {
                reached |= request.Text == "first";
                return request.Text == "first" ? failing.Task.WaitAsync(ct) : Task.CompletedTask;
            };
            workspace.Bridge.Failure = request => request.Text == "first"
                ? new(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, "failed") : null;
        }
        else
        {
            workspace.Bridge.Script = slow;
        }

        // The first window's tab closes with its project, so the thread's controller stands for what it held.
        var thread = await AgentThreadRemoteControl.CreateThreadAsync(
            workspace, workspace.ProjectPath, workspace.ProviderDescriptors[0], null, null, null, default);
        Guid id = thread.Id;
        var left = workspace.ThreadSessions.ForProject(workspace.ProjectPath);
        var controller = left.GetOrCreate(workspace, id);
        await controller.LoadAsync(thread, default);
        Task run = Task.CompletedTask;
        if (runs)
        {
            run = controller.SubmitAsync(Message(workspace, "first"));
            await HeadlessTestHelpers.WaitUntilAsync(() => reached, message: combination);
        }

        var note = new AgentReviewNote(Guid.NewGuid(), 1, "Too dark");
        AgentQueuedMessage[] messages = payload switch
        {
            "mentions" => [Message(workspace, "Make @Title red", [Element("one")]), Message(workspace, "Delete @Title", [Element("two")])],
            "notes" => [Message(workspace, AgentReviewNoteItem.TextOf(1), notes: [note])],
            _ => [Message(workspace, "queued")]
        };
        foreach (var message in messages)
            await controller.SubmitAsync(hold == "scheduled" ? Scheduled(message) : message);
        if (hold == "stopped")
        {
            await controller.StopAsync();
            if (!endsLate)
                await run.WaitAsync(s_timeout);
        }
        else if (hold == "failed")
        {
            failing.Release();
            await run.WaitAsync(s_timeout);
        }
        if (payload == "draft")
            await left.SaveDraftByKeyAsync(AgentDraftStore.Key(id), new("old draft", []));

        AgentTabTestWorkspace window = departure is "quit" or "move" ? second : workspace;
        string path = departure == "rename" ? Rename(workspace.ProjectPath) : workspace.ProjectPath;
        Task quit = Task.CompletedTask;
        if (departure == "quit")
            quit = workspace.ThreadSessions.DisposeAsync().AsTask();
        else
            workspace.ThreadSessions.StopTurnsOfProjectsNotLoaded(loaded => departure == "rename" && loaded == path, departure);
        Task GoneAsync() => departure == "quit"
            ? quit.WaitAsync(s_timeout)
            : HeadlessTestHelpers.WaitUntilAsync(() => !left.IsLeaving, message: combination);
        if (!endsLate)
            await GoneAsync();

        using var there = new AgentTabViewModel(window, workspace.Editor, path);
        Task loading = there.InitializeAsync();
        // A tab of the same project waits for the turn to stop; any other one opens while it still stops.
        if (departure == "close")
            stopped.Release();
        await loading.WaitAsync(s_timeout);
        await HeadlessTestHelpers.WaitUntilAsync(() => controller.QueuedMessages.Count == 0, message: combination);
        Assert.That(there.SelectedThreadId, Is.EqualTo(id), combination);
        string shown = there.Prompt ?? "";
        bool noteShown = there.Notes.Count > 0;
        if (meanwhile == "writes")
        {
            there.Prompt = shown.Length == 0 ? "more" : shown + "\n\nmore";
        }
        else if (meanwhile == "clears")
        {
            there.Prompt = null;
            there.RemoveAllNotes();
        }
        stopped.Release();
        await run.WaitAsync(s_timeout);
        await GoneAsync();

        string composer = there.Prompt ?? "";
        int composerNotes = there.Notes.Count;
        there.Dispose();
        await window.ThreadSessions.DisposeAsync();
        var draft = await SavedDraftAsync(workspace, path, id);
        string saved = draft?.Prompt ?? "";
        string[] sent = [.. (await workspace.Runtime.LoadTimelineAsync(path, id)).OfType<AgentUserMessage>().Select(item => item.Text)];

        // What the new place held when the user cleared it is gone for good.
        int Kept(string text) => meanwhile == "clears" && shown.Contains(text, StringComparison.Ordinal) ? 0 : 1;
        List<string> order = [];
        if (hold == "inFlight")
            order.Add("first");
        order.AddRange(messages.Where(message => message.Notes is not { Count: > 0 }).Select(message => message.Text.Split(' ')[0]));
        if (payload == "draft")
            order.Add("old");
        if (meanwhile == "writes")
            order.Add("more");
        Assert.Multiple(() =>
        {
            Assert.That(saved.Split("\n\n", StringSplitOptions.RemoveEmptyEntries).Select(part => part.Split(' ')[0]),
                Is.EqualTo(order.Where(word => Kept(word) == 1)), combination);
            Assert.That(sent, Is.EqualTo(runs && hold != "inFlight" ? new[] { "first" } : []), combination);
            Assert.That(saved, Is.EqualTo(composer), $"The composer differs from the saved draft: {combination}");
            Assert.That(draft?.Notes?.Count ?? 0, Is.EqualTo(composerNotes), combination);
            Assert.That(CountOf(saved, "first"), Is.EqualTo(hold == "inFlight" ? Kept("first") : 0), combination);
            Assert.That(CountOf(saved, "more"), Is.EqualTo(meanwhile == "writes" ? 1 : 0), combination);
            switch (payload)
            {
                case "plain":
                    Assert.That(CountOf(saved, "queued"), Is.EqualTo(Kept("queued")), combination);
                    break;
                case "draft":
                    Assert.That(CountOf(saved, "queued"), Is.EqualTo(Kept("queued")), combination);
                    Assert.That(CountOf(saved, "old draft"), Is.EqualTo(Kept("old draft")), combination);
                    break;
                case "notes":
                    Assert.That(saved, Does.Not.Contain(AgentReviewNoteItem.TextOf(1)), combination);
                    Assert.That(draft?.Notes?.Count(item => item.Id == note.Id) ?? 0,
                        Is.EqualTo(meanwhile == "clears" && noteShown ? 0 : 1), combination);
                    break;
                case "mentions":
                    Assert.That(CountOf(saved, "Make "), Is.EqualTo(Kept("Make ")), combination);
                    Assert.That(CountOf(saved, "Delete "), Is.EqualTo(Kept("Delete ")), combination);
                    if (Kept("Make ") == 1)
                        Assert.That(TargetAfter(draft, "Make"), Is.EqualTo("one"), combination);
                    if (Kept("Delete ") == 1)
                        Assert.That(TargetAfter(draft, "Delete"), Is.EqualTo("two"), combination);
                    break;
            }
        });
    }

    private static Task WriteProjectAsync(string path)
        => File.WriteAllTextAsync(path, JsonSerializer.Serialize(new { Id = Guid.NewGuid() }));

    private static string DraftsFile(AgentTabTestWorkspace workspace)
        => Directory.GetFiles(workspace.Root, "drafts.json", SearchOption.AllDirectories).Single();

    private static FileStream Block(string file) => File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

    private static Task PendingWrites(AgentProjectThreadSessions project)
        => (Task)typeof(AgentProjectThreadSessions).GetField("_draftWrites", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(project)!;

    private static Task SaveNow(AgentTabViewModel tab)
        => (Task)typeof(AgentTabViewModel).GetMethod("SaveDraftAsync", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(tab, null)!;

    private static Task SubmitAsync(AgentTabViewModel tab, bool steer, DateTimeOffset? sendAt)
        => (Task)typeof(AgentTabViewModel).GetMethod("SubmitAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(tab, [steer, sendAt])!;

    private static string Rename(string path)
    {
        string renamed = path + ".renamed";
        File.Move(path, renamed);
        return renamed;
    }

    // A provider whose turn with this text only ends once it is stopped, and then takes until stopped to let go of it.
    private static Func<AgentTurnRequest, CancellationToken, Task> UntilStopped(string text, Task stopped, Action reached)
        => async (request, ct) =>
        {
            if (request.Text != text)
                return;
            reached();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch (OperationCanceledException)
            {
                await stopped;
                throw;
            }
        };

    // A turn that runs, or whose message the agent does not have yet, with "queued" waiting behind it.
    private static async Task<(AgentTabViewModel Model, Guid Id, Task Run)> RunWithQueuedMessageAsync(
        AgentTabTestWorkspace workspace, Task stopped, bool inFlight)
    {
        bool reached = false;
        var slow = UntilStopped("running", stopped, () => reached = true);
        if (inFlight)
            workspace.Bridge.BeforeUserMessage = slow;
        else
            workspace.Bridge.Script = slow;

        var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        model.Prompt = "running";
        Task run = model.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => reached && (inFlight || model.Timeline.OfType<AgentUserItem>().Any()));
        model.Prompt = "queued";
        await model.SendAsync();
        Assert.That(model.QueuedMessages.Single().Text, Is.EqualTo("queued"));
        return (model, model.SelectedThread!.Id, run);
    }

    private static AgentQueuedMessage Message(AgentTabTestWorkspace workspace, string text,
        AgentContextMention[]? mentions = null, AgentReviewNote[]? notes = null, AgentUserAttachment[]? files = null)
        => new(workspace.Editor, workspace.ProviderDescriptors[0], text, true, files ?? [], [], mentions, notes);

    private static AgentQueuedMessage Scheduled(AgentQueuedMessage message)
    {
        message.SendAt = DateTimeOffset.UtcNow.AddDays(1);
        return message;
    }

    private static AgentContextMention Element(string elementId, string token = "@Title")
        => new(AgentContextMentionKind.Element, "Title", elementId, Token: token, ElementId: elementId);

    private static async Task<AgentDraft?> SavedDraftAsync(AgentTabTestWorkspace workspace, string path, Guid id)
        => (await new AgentDraftStore(workspace.Root).LoadByKeyAsync(path, AgentDraftStore.Key(id))).Draft;

    // A composer saves a moment after its last change.
    private static async Task WaitUntilSavedAsync(AgentTabTestWorkspace workspace, string path, Guid id, string prompt)
    {
        var elapsed = Stopwatch.StartNew();
        while ((await SavedDraftAsync(workspace, path, id))?.Prompt != prompt)
        {
            Assert.That(elapsed.Elapsed, Is.LessThan(s_timeout), $"\"{prompt}\" was not saved.");
            await Task.Delay(10);
        }
    }

    private static int CountOf(string text, string part) => text.Split(part).Length - 1;

    // The element that the composer would send for the mention after the verb.
    private static string? TargetAfter(AgentDraft? draft, string verb)
    {
        string token = Regex.Match(draft?.Prompt ?? "", verb + @" (@[\w-]+)").Groups[1].Value;
        return draft?.Mentions?.LastOrDefault(mention => string.Equals(mention.Token, token, StringComparison.OrdinalIgnoreCase))
            ?.ElementId;
    }

    // Released at the end of the test at the latest, as a turn that is still stopping keeps its workspace from closing.
    private sealed class Gate : IDisposable
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Task => _released.Task;

        public void Release() => _released.TrySetResult();

        public void Dispose() => Release();
    }
}
