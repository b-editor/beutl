using System.Collections.Concurrent;
using System.Reactive.Disposables;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Language;
using Beutl.RemoteControl;
using Beutl.Services;
using Beutl.Services.OtherComputers;
using Beutl.Services.ProjectSync;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests.ProjectSync;

// A project of another computer in the window of this one.
[TestFixture, NonParallelizable]
public sealed class OtherProjectWindowTests
{
    private const string StudioName = "Studio PC";
    private const string Trip = "Summer trip";
    private SyncedWindow _window = null!;

    private SyncedComputer Studio => _window.Studio;

    private OperatedProject Operated => _window.Studio.Operated;

    private static MainViewModel Main => TestShell.MainViewModel;

    private static OtherProjectViewModel? Shown => Main.OtherProject.Value;

    private static AgentTabViewModel Agents => Shown!.Agents.Value!;

    [TearDown]
    public async Task TearDown()
    {
        if (_window is not null) await _window.DisposeAsync();
        _window = null!;
    }

    private static RemoteTimelineElement Element(string name, double start, double length)
        => new(Guid.NewGuid().ToString("D"), name, start, length, RemoteTimelineElementKind.Video, "#77D383", IsEnabled: true);

    private static RemoteTimelineOverview Timeline(string id, params RemoteTimelineElement[] elements)
        => new(id, "/Users/user/Videos/Summer trip/Main.scene", 12, "30", [new RemoteTimelineTrack(0, "", elements)], elements.Length, IsTruncated: false);

    // The studio has a project that can be used from here, and the lists of this computer know of it.
    private async Task<RecentProjectItem> ListAsync(TimeSpan? peerTimeout = null)
    {
        _window = await SyncedWindow.OpenAsync(StudioName, peerTimeout: peerTimeout);
        var project = new RemoteProject(
            "id-trip", Trip, "C:\\Videos\\Summer trip\\Summer trip.bep", false, 0, 0, RemoteAgentState.Idle, false, DateTime.Today.AddHours(-1),
            new RemoteSceneSummary(1920, 1080, "30", 12));
        Studio.Listed.Add((project, []));
        Operated.Set(project, () => Studio.Listed.Single(listed => listed.Project.Id == project.Id).Project, Timeline(project.Id, Element("Clip 1", 0, 12), Element("Title", 2, 3)));
        Operated.Providers = new RemoteAgentProviders(
            [new RemoteAgentProvider("claude-code", "Claude Code", true, [new RemoteAgentModel("opus", "Claude Opus", [], IsDefault: true)], "ClaudeCode", "2.1.358")], "claude-code");
        Studio.Tell();
        await SyncedWindow.UntilAsync(() => SyncedWindow.List.Rows.OfType<RecentProjectItem>().Any(item => item.Name == Trip), "The project is not listed.");
        return SyncedWindow.GetItem(Trip, isElsewhere: true);
    }

    private static async Task UntilOpenAsync()
    {
        await SyncedWindow.UntilAsync(() => Shown is { State.Value: OtherProjectState.Open, Agents.Value: not null }, "The project does not open.");
        HeadlessTestHelpers.Render(2);
    }

    private async Task OpenAsync(TimeSpan? peerTimeout = null)
    {
        SyncedWindow.List.Open(await ListAsync(peerTimeout));
        await UntilOpenAsync();
    }

    private static string[] ReadTexts() =>
    [
        .. Agents.DisplayTimeline.Select(item => item switch
        {
            AgentUserItem user => $"> {user.Text}",
            AgentAssistantItem assistant => assistant.Text,
            _ => "",
        }).Where(text => text.Length > 0),
    ];

    private static Task UntilTextsAsync(params string[] texts)
        => SyncedWindow.UntilAsync(() => ReadTexts().SequenceEqual(texts), $"The conversation is not {string.Join(" | ", texts)}.");

    // A click in the list.
    [AvaloniaTest]
    public async Task A_project_opens_over_there_and_the_one_here_stays_loaded()
    {
        RecentProjectItem item = await ListAsync();
        string own = _window.CreateProject("Interview");
        await TestShell.Project.OpenProject(own);
        await SyncedWindow.UntilAsync(() => SyncedWindow.List.SelectedItem.Value?.Name == "Interview", "The own project is not selected.");
        HeadlessTestHelpers.Render(2);

        _window.ListBox.SelectedItem = item;
        await UntilOpenAsync();
        TextBlock[] title = [.. _window.Window.GetVisualDescendants().OfType<TitleBreadcrumbBar>().Single().GetVisualDescendants().OfType<TextBlock>().Where(text => text.IsEffectivelyVisible)];
        Assert.Multiple(() =>
        {
            Assert.That(TestShell.Project.Sessions.ActiveSession.Value, Is.Null);
            Assert.That(TestShell.Project.Sessions.Find(own), Is.Not.Null, "It stays loaded with its edits.");
            Assert.That(SyncedWindow.List.ShowsStartScreen.Value, Is.False);
            Assert.That(SyncedWindow.List.SelectedItem.Value, Is.SameAs(item));
            Assert.That(item.IsLoaded.Value, Is.True);
            Assert.That(title.Select(text => text.Text), Is.EqualTo(new[] { StudioName, "Summer trip.bep" }));
            Assert.That(Main.WindowTitle.Value, Is.EqualTo("Beutl - Summer trip.bep (Studio PC)"));
            Assert.That(Operated.OpenCount, Is.EqualTo(1));
        });

        SyncedWindow.List.Open(SyncedWindow.GetItem("Interview"));
        await SyncedWindow.UntilAsync(() => TestShell.Project.Sessions.ActiveSession.Value?.FilePath == own, "The own project does not come back.");
        await SyncedWindow.UntilAsync(() => Operated.OpenCount == 0, "The studio still has the project open for this computer.");
        Assert.Multiple(() =>
        {
            Assert.That(Shown, Is.Null);
            Assert.That(SyncedWindow.List.SelectedItem.Value?.Name, Is.EqualTo("Interview"));
            Assert.That(item.IsLoaded.Value, Is.False);
            Assert.That(Main.WindowTitle.Value, Is.EqualTo("Beutl - Interview.bep"));
        });
    }

    [AvaloniaTest]
    public async Task Closing_it_leads_to_the_start_screen([Values] bool byMenu)
    {
        await OpenAsync();
        if (byMenu)
        {
            Assert.That(Main.MenuBar.CloseProject.CanExecute(), Is.True);
            await Main.MenuBar.CloseProject.ExecuteAsync();
        }
        else
        {
            FAMenuFlyout menu = (await _window.OpenMenuAsync(SyncedWindow.GetItem(Trip, isElsewhere: true)))!;
            menu.Items.OfType<FAMenuFlyoutItem>().Single(item => item.IsVisible && item.Text == Strings.ProjectList_CloseProject)
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.Hide();
        }

        await SyncedWindow.UntilAsync(() => Shown is null && Operated.OpenCount == 0, "It is still open.");
        Assert.Multiple(() =>
        {
            Assert.That(SyncedWindow.List.ShowsStartScreen.Value, Is.True);
            Assert.That(SyncedWindow.List.SelectedItem.Value, Is.Null);
            Assert.That(Main.MenuBar.CloseProject.CanExecute(), Is.False);
        });
    }

    [AvaloniaTest]
    public async Task Another_one_takes_its_place()
    {
        await OpenAsync();
        OtherProjectViewModel first = Shown!;
        RemoteProject other = Studio.Listed[0].Project with { Id = "id-other", Name = "Gameplay" };
        Studio.Listed.Add((other, []));
        Studio.Tell();
        await SyncedWindow.UntilAsync(() => SyncedWindow.List.Rows.OfType<RecentProjectItem>().Any(item => item.Name == "Gameplay"), "The other one is not listed.");
        SyncedWindow.List.Open(SyncedWindow.GetItem("Gameplay", isElsewhere: true));
        await SyncedWindow.UntilAsync(() => Shown is { HasFailed.Value: true }, "Nothing tells that it cannot be opened.");
        Assert.Multiple(() =>
        {
            Assert.That(Shown, Is.Not.SameAs(first));
            Assert.That(Shown!.Notice.Value!.Text, Is.EqualTo(string.Format(SyncStrings.There_Gone, StudioName)));
            Assert.That(Shown.Notice.Value.ActionText, Is.EqualTo(SyncStrings.OpenAgain));
            Assert.That(SyncedWindow.List.SelectedItem.Value?.Name, Is.EqualTo("Gameplay"));
        });

        // It is there again.
        Operated.Set(other, () => other, Timeline(other.Id));
        Shown!.Notice.Value!.Action!();
        await UntilOpenAsync();
    }

    [AvaloniaTest]
    public async Task An_older_Beutl_over_there_has_to_be_updated()
    {
        await ListAsync(TimeSpan.FromSeconds(1));
        await Studio.StopAsync();
        Operated.IsOld = true;
        await Studio.StartAsync();
        await SyncedWindow.UntilAsync(() => !SyncedWindow.GetItem(Trip, isElsewhere: true).IsAway.Value, "The studio is not there.");
        SyncedWindow.List.Open(SyncedWindow.GetItem(Trip, isElsewhere: true));
        await SyncedWindow.UntilAsync(() => Shown is { HasFailed.Value: true }, "Nothing tells that it cannot be opened.");
        Assert.That(Shown!.Notice.Value!.Text, Is.EqualTo(string.Format(SyncStrings.There_TooOldToOpen, StudioName, BeutlApplication.Version)));
    }

    [AvaloniaTest]
    public async Task The_timeline_shows_the_elements_and_cannot_be_changed()
    {
        await OpenAsync();
        TimelineTabView view = _window.Window.GetVisualDescendants().OfType<TimelineTabView>().Single();
        string?[] ReadNames() =>
        [
            .. view.GetVisualDescendants().OfType<ElementView>().OrderBy(element => element.Bounds.X)
                .Select(element => element.FindControl<TextBlock>("textBlock")!.Text).Order(StringComparer.Ordinal),
        ];
        Assert.That(ReadNames(), Is.EqualTo(new[] { "Clip 1", "Title" }));

        Operated.Show(Timeline(Operated.Id, [.. Operated.Timeline.Tracks[0].Elements.Skip(1), Element("Caption", 6, 2)]));
        await SyncedWindow.UntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return ReadNames().SequenceEqual(["Caption", "Title"]);
        }, "The timeline does not show what has changed.");

        ElementView title = view.GetVisualDescendants().OfType<ElementView>().Single(element => element.FindControl<TextBlock>("textBlock")!.Text == "Title");
        Border body = title.FindControl<Border>("border")!;
        Point middle = body.TranslatePoint(new Point(body.Bounds.Width / 2, body.Bounds.Height / 2), _window.Window)!.Value;
        _window.Window.MouseDown(middle, MouseButton.Left);
        _window.Window.MouseMove(middle + new Vector(40, 0));
        _window.Window.MouseUp(middle + new Vector(40, 0), MouseButton.Left);
        _window.Window.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
        HeadlessTestHelpers.Render();
        Assert.Multiple(() =>
        {
            Assert.That(ReadNames(), Is.EqualTo(new[] { "Caption", "Title" }));
            Assert.That(Shown!.Timeline.SelectedElements, Is.Empty);
            Assert.That(Shown.Timeline.Scene.Children.Single(element => element.Name.Value == "Title").Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
        });
    }

    [AvaloniaTest]
    public async Task The_tracks_have_the_names_that_they_have_over_there()
    {
        await OpenAsync();
        await ShowAsync("Titles");
        await ShowAsync("Captions");
        await ShowAsync("");

        async Task ShowAsync(string name)
        {
            RemoteTimelineTrack track = Operated.Timeline.Tracks[0];
            Operated.Show(Operated.Timeline with { Tracks = [track with { Index = 2, Name = name }] });
            (int, string)[] expected = name.Length > 0 ? [(2, name)] : [];
            await SyncedWindow.UntilAsync(
                () => Shown!.Timeline.Scene.Children.All(element => element.ZIndex.Value == 2)
                    && Shown.Timeline.Scene.Layers.Select(layer => (layer.ZIndex.Value, layer.Name.Value)).SequenceEqual(expected),
                $"The track is not called \"{name}\".");
        }
    }

    [AvaloniaTest]
    public async Task A_message_goes_to_the_agent_over_there()
    {
        await OpenAsync();
        Assert.That(Agents.ProviderStatusLabel, Is.EqualTo($"{string.Format(AgentStrings.ProviderElsewhere, StudioName, "Claude Code")} · v2.1.358"));
        Agents.Prompt = "Shorten the title";
        Task sending = Agents.SendAsync();
        await SyncedWindow.UntilAsync(() => Operated.Asked.OfType<RemoteThreadSendParams>().Any(), "Nothing was sent.");
        RemoteThreadSendParams sent = Operated.Asked.OfType<RemoteThreadSendParams>().Single();
        Guid thread = Guid.Parse(sent.ThreadId);
        await UntilTextsAsync("> Shorten the title");
        Assert.Multiple(() =>
        {
            Assert.That(sent.Text, Is.EqualTo("Shorten the title"));
            Assert.That(Agents.IsRunning, Is.True);
            Assert.That(Agents.SelectedThreadId, Is.EqualTo(thread));
        });

        Operated.Finish(thread, "It is shorter now.");
        await sending;
        await SyncedWindow.UntilAsync(() => !Agents.IsRunning, "The turn does not end.");
        await UntilTextsAsync("> Shorten the title", "It is shorter now.");
        Assert.That(Agents.CanSend, Is.False, "There is nothing to send.");
    }

    // One that the user answers here, and one that somebody answers over there.
    [AvaloniaTest]
    public async Task An_agent_asks_here([Values] bool isAnsweredHere)
    {
        Guid thread = Guid.Empty;
        await OpenAsync();
        Agents.Prompt = "Convert the clip";
        Task sending = Agents.SendAsync();
        await SyncedWindow.UntilAsync(() => Operated.Asked.OfType<RemoteThreadSendParams>().Any(), "Nothing was sent.");
        thread = Guid.Parse(Operated.Asked.OfType<RemoteThreadSendParams>().Single().ThreadId);
        AgentPermissionRequest request = Operated.AskPermission(thread, "Bash", "ffmpeg -i clip.mov clip.mp4");
        await SyncedWindow.UntilAsync(() => Agents.HasActivePermission, "Nobody is asked.");

        if (isAnsweredHere)
        {
            Agents.ActivePermission!.Respond(AgentPermissionDecision.AllowOnce);
            await SyncedWindow.UntilAsync(() => Operated.Asked.OfType<RemotePermissionResponseParams>().Any(), "The answer does not arrive.");
            RemotePermissionResponseParams answer = Operated.Asked.OfType<RemotePermissionResponseParams>().Single();
            Assert.That((answer.RequestId, answer.Decision), Is.EqualTo((request.RequestId, RemotePermissionDecision.AllowOnce)));
        }
        else
        {
            Operated.SetState(thread, RemoteAgentState.Working);
            Operated.Tell(new AgentPermissionResolved(thread, Operated.GetTurn(thread), DateTimeOffset.UtcNow, request.RequestId, AgentPermissionDecision.RejectOnce, WasPresented: true));
        }

        await SyncedWindow.UntilAsync(
            () => !Agents.HasActivePermission && Agents.Timeline.OfType<AgentPermissionItem>().Any(item => item.RequestId == request.RequestId),
            "The question stays.");
        AgentPermissionItem permission = Agents.Timeline.OfType<AgentPermissionItem>().Single(item => item.RequestId == request.RequestId);
        Assert.That(permission.ResolutionText, Is.EqualTo(isAnsweredHere
            ? $"{AgentStrings.AllowOnce} · {request.ToolName}"
            : $"{AgentStrings.RejectOnce} · {request.ToolName}"));
        Operated.Finish(thread, "Done.");
        await sending;
        Assert.That(Operated.Asked.OfType<RemotePermissionResponseParams>().Count(), Is.EqualTo(isAnsweredHere ? 1 : 0));
    }

    // The callback ignores the token and completes when PermissionAnsweredElsewhere is told, so the answer would be sent
    // before the token ends the wait unless the request is already settled over there.
    [AvaloniaTest]
    public async Task An_answer_that_comes_while_it_is_told_is_not_sent_back()
    {
        await OpenAsync();
        await using var session = new OtherProjectSession(_window.Laptop.Host, Studio.Key, StudioName, Studio.Listed.Single().Project);
        session.Open();
        using var runtime = new OtherProjectAgentRuntime(session, "probe.bep");
        await runtime.LoadProvidersAsync(CancellationToken.None);
        // Without RunContinuationsAsynchronously, the runtime's wait resumes before PermissionAnsweredElsewhere returns.
        var permission = new TaskCompletionSource<AgentPermissionDecision>();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var told = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbacks = new AgentTurnCallbacks(
            _ => { },
            (_, _) => { asked.TrySetResult(); return permission.Task; },
            (request, _) => Task.FromResult<IReadOnlyDictionary<string, string[]>>(new Dictionary<string, string[]> { [request.Questions[0].Id] = ["Blue"] }))
        {
            PermissionAnsweredElsewhere = (_, decision) =>
            {
                permission.TrySetResult(decision);
                told.TrySetResult();
            }
        };
        AgentThreadMetadata thread = await runtime.CreateThreadAsync("probe.bep", runtime.GetProviders()[0], "Probe");
        await runtime.LoadTimelineAsync("probe.bep", thread.Id);
        Task<AgentTurnSummary> turn = runtime.RunTurnAsync(new AgentTurnRequest(thread.Id, Guid.NewGuid(), "Ask"), callbacks, CancellationToken.None);
        await SyncedWindow.UntilAsync(() => Operated.Asked.OfType<RemoteThreadSendParams>().Any(), "Nothing was sent.");
        AgentPermissionRequest request = Operated.AskPermission(thread.Id, "Bash", "ls");
        await asked.Task.WaitAsync(TestLimits.Hang);
        Operated.Tell(new AgentPermissionResolved(thread.Id, Operated.GetTurn(thread.Id), DateTimeOffset.UtcNow, request.RequestId, AgentPermissionDecision.RejectOnce, WasPresented: true));
        await told.Task.WaitAsync(TestLimits.Hang);

        // The question's answer is processed after any permission answer that the runtime sent when told.
        Operated.AskQuestion(thread.Id, new AgentQuestion("color", "Which color?", [new("Blue"), new("Red")]));
        await SyncedWindow.UntilAsync(() => Operated.Asked.OfType<RemoteQuestionAnswerParams>().Any(), "The answer does not arrive.");
        Operated.Finish(thread.Id, "Done.");
        await turn.WaitAsync(TestLimits.Hang);
        Assert.That(Operated.Asked.OfType<RemotePermissionResponseParams>(), Is.Empty);
    }

    // Answered on the computer that has the project, while the card shows here.
    [AvaloniaTest]
    public async Task A_question_answered_over_there_shows_answered_here()
    {
        await OpenAsync();
        Agents.Prompt = "Prepare a title";
        Task sending = Agents.SendAsync();
        await SyncedWindow.UntilAsync(() => Operated.Asked.OfType<RemoteThreadSendParams>().Any(), "Nothing was sent.");
        Guid thread = Guid.Parse(Operated.Asked.OfType<RemoteThreadSendParams>().Single().ThreadId);
        AgentUserQuestionRequest request = Operated.AskQuestion(thread, new AgentQuestion("color", "Which color?", [new("Blue"), new("Red")]));
        await SyncedWindow.UntilAsync(() => Agents.HasActiveQuestion, "Nobody is asked.");

        Operated.SetState(thread, RemoteAgentState.Working);
        Operated.Tell(new AgentUserQuestionResolved(thread, Operated.GetTurn(thread), DateTimeOffset.UtcNow, request.RequestId, Answered: true));

        await SyncedWindow.UntilAsync(
            () => !Agents.HasActiveQuestion && Agents.Timeline.OfType<AgentQuestionItem>().Any(item => item.RequestId == request.RequestId),
            "The question stays.");
        AgentQuestionItem card = Agents.Timeline.OfType<AgentQuestionItem>().Single(item => item.RequestId == request.RequestId);
        Assert.Multiple(() =>
        {
            Assert.That(card.IsPending, Is.False);
            Assert.That(card.ResolutionText, Is.EqualTo(AgentStrings.Answered));
            Assert.That(card.WasAnswered, Is.True);
        });

        Operated.Finish(thread, "Done.");
        await sending;
        Assert.That(Operated.Asked.OfType<RemoteQuestionAnswerParams>(), Is.Empty);

        await Agents.NewThreadAsync();
        await Agents.SelectThreadAsync(Agents.Threads.Single(known => known.Id == thread));
        await SyncedWindow.UntilAsync(() => Agents.Timeline.OfType<AgentQuestionItem>().Any(), "The question does not show again.");
        Assert.That(Agents.Timeline.OfType<AgentQuestionItem>().Single().ResolutionText, Is.EqualTo(AgentStrings.Answered));
    }

    // Skipped over there, or the turn ended before it was answered.
    [AvaloniaTest]
    public async Task A_question_resolved_over_there_without_an_answer_shows_closed()
    {
        await OpenAsync();
        Agents.Prompt = "Prepare a title";
        Task sending = Agents.SendAsync();
        await SyncedWindow.UntilAsync(() => Operated.Asked.OfType<RemoteThreadSendParams>().Any(), "Nothing was sent.");
        Guid thread = Guid.Parse(Operated.Asked.OfType<RemoteThreadSendParams>().Single().ThreadId);
        AgentUserQuestionRequest request = Operated.AskQuestion(thread, new AgentQuestion("color", "Which color?", [new("Blue"), new("Red")]));
        await SyncedWindow.UntilAsync(() => Agents.HasActiveQuestion, "Nobody is asked.");

        Operated.SetState(thread, RemoteAgentState.Working);
        Operated.Tell(new AgentUserQuestionResolved(thread, Operated.GetTurn(thread), DateTimeOffset.UtcNow, request.RequestId, Answered: false));

        await SyncedWindow.UntilAsync(
            () => !Agents.HasActiveQuestion && Agents.Timeline.OfType<AgentQuestionItem>().Any(item => item.RequestId == request.RequestId),
            "The question stays.");
        AgentQuestionItem card = Agents.Timeline.OfType<AgentQuestionItem>().Single(item => item.RequestId == request.RequestId);
        Assert.Multiple(() =>
        {
            Assert.That(card.IsPending, Is.False);
            Assert.That(card.ResolutionText, Is.EqualTo(AgentStrings.RequestClosed));
            Assert.That(card.WasAnswered, Is.False);
        });

        Operated.Finish(thread, "Done.");
        await sending;
        Assert.That(Operated.Asked.OfType<RemoteQuestionAnswerParams>(), Is.Empty);
    }

    [AvaloniaTest]
    public async Task A_question_answered_over_there_leaves_another_one_open_here()
    {
        await OpenAsync();
        Agents.Prompt = "Prepare a title";
        Task sending = Agents.SendAsync();
        await SyncedWindow.UntilAsync(() => Operated.Asked.OfType<RemoteThreadSendParams>().Any(), "Nothing was sent.");
        Guid thread = Guid.Parse(Operated.Asked.OfType<RemoteThreadSendParams>().Single().ThreadId);
        AgentUserQuestionRequest first = Operated.AskQuestion(thread, new AgentQuestion("first", "First?", [new("One"), new("Two")]));
        await SyncedWindow.UntilAsync(() => Agents.HasActiveQuestion, "Nobody is asked.");
        int activeQuestionChanges = 0;
        void OnChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(AgentTabViewModel.ActiveQuestion))
                Interlocked.Increment(ref activeQuestionChanges);
        }

        Agents.PropertyChanged += OnChanged;
        AgentUserQuestionRequest second;
        try
        {
            second = Operated.AskQuestion(thread, new AgentQuestion("second", "Second?", [new("Blue"), new("Red")]));
            await SyncedWindow.UntilAsync(() => Volatile.Read(ref activeQuestionChanges) > 0, "The second question does not show.");
        }
        finally
        {
            Agents.PropertyChanged -= OnChanged;
        }

        Operated.SetState(thread, RemoteAgentState.Working);
        Operated.Tell(new AgentUserQuestionResolved(thread, Operated.GetTurn(thread), DateTimeOffset.UtcNow, first.RequestId, Answered: true));
        await SyncedWindow.UntilAsync(
            () => Agents.ActiveQuestion?.RequestId == second.RequestId
                && Agents.Timeline.OfType<AgentQuestionItem>().Any(item => item.RequestId == first.RequestId),
            "The first question stays.");
        AgentQuestionItem firstCard = Agents.Timeline.OfType<AgentQuestionItem>().Single(item => item.RequestId == first.RequestId);
        AgentQuestionItem secondCard = Agents.ActiveQuestion!;
        Assert.Multiple(() =>
        {
            Assert.That(firstCard.RequestId, Is.EqualTo(first.RequestId));
            Assert.That(firstCard.ResolutionText, Is.EqualTo(AgentStrings.Answered));
            Assert.That(secondCard.RequestId, Is.EqualTo(second.RequestId));
            Assert.That(secondCard.IsPending, Is.True);
        });

        secondCard.Questions[0].SelectedIndex = 0;
        secondCard.Advance();
        await SyncedWindow.UntilAsync(() => Operated.Asked.OfType<RemoteQuestionAnswerParams>().Any(), "The answer does not arrive.");
        RemoteQuestionAnswerParams sent = Operated.Asked.OfType<RemoteQuestionAnswerParams>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(sent.RequestId, Is.EqualTo(second.RequestId));
            Assert.That(sent.Answers["second"], Is.EqualTo(new[] { "Blue" }));
        });

        Operated.Finish(thread, "Done.");
        await sending;
        await SyncedWindow.UntilAsync(
            () => !Agents.HasActiveQuestion && Agents.Timeline.OfType<AgentQuestionItem>().Count() == 2, "The second question stays.");
        Assert.Multiple(() =>
        {
            Assert.That(Operated.Asked.OfType<RemoteQuestionAnswerParams>().Count(), Is.EqualTo(1));
            Assert.That(Agents.Timeline.OfType<AgentQuestionItem>().Single(item => item.RequestId == first.RequestId).ResolutionText,
                Is.EqualTo(AgentStrings.Answered));
            Assert.That(Agents.Timeline.OfType<AgentQuestionItem>().Single(item => item.RequestId == second.RequestId).ResolutionText,
                Is.EqualTo($"{AgentStrings.Answered} · Blue"));
        });
    }

    [AvaloniaTest]
    public async Task A_question_half_filled_here_is_cleared_of_its_secret_when_answered_over_there()
    {
        await OpenAsync();
        Agents.Prompt = "Prepare a title";
        Task sending = Agents.SendAsync();
        await SyncedWindow.UntilAsync(() => Operated.Asked.OfType<RemoteThreadSendParams>().Any(), "Nothing was sent.");
        Guid thread = Guid.Parse(Operated.Asked.OfType<RemoteThreadSendParams>().Single().ThreadId);
        AgentUserQuestionRequest request = Operated.AskQuestion(thread,
            new AgentQuestion("color", "Which color?", [new("Blue"), new("Red")]),
            new AgentQuestion("label", "Name?"),
            new AgentQuestion("secret", "Secret?", IsSecret: true));
        await SyncedWindow.UntilAsync(() => Agents.HasActiveQuestion, "Nobody is asked.");
        AgentQuestionItem question = Agents.ActiveQuestion!;
        question.Questions[0].SelectedIndex = 1;
        question.Advance();
        question.Questions[1].Text = "Opening";
        question.Advance();
        question.Questions[2].Text = "hunter2";
        Assert.That((question.IsPending, question.Questions[2].Text), Is.EqualTo((true, "hunter2")));

        Operated.SetState(thread, RemoteAgentState.Working);
        Operated.Tell(new AgentUserQuestionResolved(thread, Operated.GetTurn(thread), DateTimeOffset.UtcNow, request.RequestId, Answered: true));

        await SyncedWindow.UntilAsync(
            () => !Agents.HasActiveQuestion && Agents.Timeline.OfType<AgentQuestionItem>().Any(item => item.RequestId == request.RequestId),
            "The question stays.");
        AgentQuestionItem card = Agents.Timeline.OfType<AgentQuestionItem>().Single(item => item.RequestId == request.RequestId);
        Assert.Multiple(() =>
        {
            Assert.That(card.IsPending, Is.False);
            Assert.That(card.ResolutionText, Is.EqualTo(AgentStrings.Answered));
            Assert.That(card.WasAnswered, Is.True);
            Assert.That(card.Questions[2].Text, Is.Null);
        });

        Operated.Finish(thread, "Done.");
        await sending;
        Assert.That(Operated.Asked.OfType<RemoteQuestionAnswerParams>(), Is.Empty);
    }

    [AvaloniaTest]
    public async Task A_question_answered_here_shows_the_summary_and_is_sent_once()
    {
        await OpenAsync();
        Agents.Prompt = "Prepare a title";
        Task sending = Agents.SendAsync();
        await SyncedWindow.UntilAsync(() => Operated.Asked.OfType<RemoteThreadSendParams>().Any(), "Nothing was sent.");
        Guid thread = Guid.Parse(Operated.Asked.OfType<RemoteThreadSendParams>().Single().ThreadId);
        AgentUserQuestionRequest request = Operated.AskQuestion(thread, new AgentQuestion("color", "Which color?", [new("Blue"), new("Red")]));
        await SyncedWindow.UntilAsync(() => Agents.HasActiveQuestion, "Nobody is asked.");
        AgentQuestionItem question = Agents.ActiveQuestion!;
        question.Questions[0].SelectedIndex = 1;
        question.Advance();

        await SyncedWindow.UntilAsync(() => Operated.Asked.OfType<RemoteQuestionAnswerParams>().Any(), "The answer does not arrive.");
        await SyncedWindow.UntilAsync(
            () => !Agents.HasActiveQuestion && Agents.Timeline.OfType<AgentQuestionItem>().Any(item => item.RequestId == request.RequestId),
            "The question stays.");
        RemoteQuestionAnswerParams sent = Operated.Asked.OfType<RemoteQuestionAnswerParams>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(sent.RequestId, Is.EqualTo(request.RequestId));
            Assert.That(sent.Answers["color"], Is.EqualTo(new[] { "Red" }));
        });

        Operated.Finish(thread, "Done.");
        await sending;
        AgentQuestionItem card = Agents.Timeline.OfType<AgentQuestionItem>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(card, Is.SameAs(question));
            Assert.That(card.IsPending, Is.False);
            Assert.That(card.WasAnswered, Is.True);
            Assert.That(card.ResolutionText, Is.EqualTo($"{AgentStrings.Answered} · Red"));
            Assert.That(Operated.Asked.OfType<RemoteQuestionAnswerParams>().Count(), Is.EqualTo(1));
        });
    }

    [AvaloniaTest]
    public async Task What_happens_over_there_shows_here()
    {
        await ListAsync();
        Guid first = Guid.NewGuid();
        Guid thread = Operated.AddThread("Titles", "claude-code",
            id => new AgentUserMessage(id, first, DateTimeOffset.UtcNow, "Make a title"),
            id => new AgentTurnStarted(id, first, DateTimeOffset.UtcNow),
            id => new AgentAssistantMessageCompleted(id, first, DateTimeOffset.UtcNow, "There is one.", "1"),
            id => new AgentTurnCompleted(id, first, DateTimeOffset.UtcNow));
        SyncedWindow.List.Open(SyncedWindow.GetItem(Trip, isElsewhere: true));
        await UntilOpenAsync();
        await Agents.SelectThreadAsync(Agents.Threads.Single(known => known.Id == thread));
        await UntilTextsAsync("> Make a title", "There is one.");

        // Its user goes on with it.
        Operated.Begin(thread, Guid.NewGuid(), "Make it red");
        await SyncedWindow.UntilAsync(() => Agents.IsRunning, "The turn does not show.");
        await UntilTextsAsync("> Make a title", "There is one.", "> Make it red");
        Operated.Finish(thread, "It is red.");
        await SyncedWindow.UntilAsync(() => !Agents.IsRunning, "The turn does not end.");
        await UntilTextsAsync("> Make a title", "There is one.", "> Make it red", "It is red.");
        Assert.That(Operated.Asked.OfType<RemoteThreadSendParams>(), Is.Empty);

        // And takes it back.
        Operated.Rewind(thread, Operated.GetTurn(thread));
        await SyncedWindow.UntilAsync(() => Shown is { Agents.Value: not null } && ReadTexts().Length == 2, "What was taken back still shows.");
        await UntilTextsAsync("> Make a title", "There is one.");
        Assert.That(Agents.SelectedThreadId, Is.EqualTo(thread));
    }

    // As when messages wait over there for the turn to end.
    [AvaloniaTest]
    public async Task The_turn_that_follows_at_once_is_followed_as_well()
    {
        await OpenAsync();
        Agents.Prompt = "Make a title";
        _ = Agents.SendAsync();
        await SyncedWindow.UntilAsync(() => Operated.Asked.OfType<RemoteThreadSendParams>().Any(), "Nothing was sent.");
        Guid thread = Guid.Parse(Operated.Asked.OfType<RemoteThreadSendParams>().Single().ThreadId);
        await UntilTextsAsync("> Make a title");

        Operated.Finish(thread, "There is one.");
        Operated.Begin(thread, Guid.NewGuid(), "Convert the clip");
        AgentPermissionRequest request = Operated.AskPermission(thread, "Bash", "ffmpeg -i clip.mov clip.mp4");

        await SyncedWindow.UntilAsync(() => Agents.HasActivePermission, "Nobody is asked.");
        await UntilTextsAsync("> Make a title", "There is one.", "> Convert the clip");
        Agents.ActivePermission!.Respond(AgentPermissionDecision.AllowOnce);
        await SyncedWindow.UntilAsync(
            () => Operated.Asked.OfType<RemotePermissionResponseParams>().Any(answer => answer.RequestId == request.RequestId), "The answer does not arrive.");
        Operated.Finish(thread, "Done.");
        await SyncedWindow.UntilAsync(() => !Agents.IsRunning, "The turn does not end.");

        // These need the agents themselves.
        Agents.Prompt = "/compact";
        Assert.That(Agents.CanSend, Is.False);
    }

    [AvaloniaTest]
    public async Task It_can_be_left_while_its_conversations_are_read()
    {
        RecentProjectItem item = await ListAsync();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Studio.Hold = method =>
        {
            if (method != RemoteThreadMethods.List) return Task.CompletedTask;

            asked.TrySetResult();
            return Task.Delay(Timeout.Infinite);
        };
        SyncedWindow.List.Open(item);
        await asked.Task.WaitAsync(TestLimits.Hang);

        await Main.OtherProjects.CloseAsync().WaitAsync(TestLimits.Hang);

        Assert.That(Shown, Is.Null);
    }

    // The same paths can be other files on this computer, such as one of a share that takes the password of whoever asks for it.
    [AvaloniaTest]
    public async Task The_files_that_a_thread_names_are_not_looked_for_here()
    {
        await ListAsync();
        string picture = _window.Laptop.Drive.WriteImage("pictures/photo.png", SkiaSharp.SKColors.Red);
        Assert.That(AgentImagePreview.FromFile(picture, "photo.png"), Is.Not.Null, "It could be shown.");
        Guid turn = Guid.NewGuid();
        Guid thread = Operated.AddThread("Pictures", "claude-code",
            id => new AgentUserMessage(id, turn, DateTimeOffset.UtcNow, "Look at this", [new AgentUserAttachment(picture, "photo.png", "image/png", null, IsImage: true)],
                Notes: [new AgentReviewNote(Guid.NewGuid(), 1, "Here", ImagePath: picture)]),
            id => new AgentTurnStarted(id, turn, DateTimeOffset.UtcNow),
            id => new AgentToolCallStarted(id, turn, DateTimeOffset.UtcNow, "1", "render", "beutl"),
            id => new AgentToolCallCompleted(id, turn, DateTimeOffset.UtcNow, "1", AgentToolStatus.Completed, [new AgentToolOutput("image", Uri: new Uri(picture).AbsoluteUri)]),
            id => new AgentAssistantMessageCompleted(id, turn, DateTimeOffset.UtcNow, $"![photo]({picture})", "1"),
            id => new AgentTurnCompleted(id, turn, DateTimeOffset.UtcNow));
        SyncedWindow.List.Open(SyncedWindow.GetItem(Trip, isElsewhere: true));
        await UntilOpenAsync();
        await Agents.SelectThreadAsync(Agents.Threads.Single(known => known.Id == thread));
        await SyncedWindow.UntilAsync(() => Agents.Timeline.OfType<AgentAssistantItem>().Any(), "The answer does not show.");
        AgentUserItem message = Agents.Timeline.OfType<AgentUserItem>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(message.Attachments.Select(attachment => (attachment.Label, attachment.Preview)), Is.EqualTo(new[] { ("photo.png", (AgentImagePreview?)null) }));
            Assert.That(message.Notes.Select(note => (note.Text, note.Picture)), Is.EqualTo(new[] { ("Here", (AgentImagePreview?)null) }));
            Assert.That(Agents.Timeline.OfType<AgentToolItem>().Single().Images, Is.Empty);
            Assert.That(Agents.Timeline.OfType<AgentAssistantItem>().Single().Images, Is.Empty);
        });
    }

    [AvaloniaTest]
    public async Task A_turn_goes_on_when_the_project_is_left_and_stops_when_the_user_stops_it()
    {
        await OpenAsync();
        Agents.Prompt = "Cut the clips";
        Task sending = Agents.SendAsync();
        await SyncedWindow.UntilAsync(() => Agents.IsRunning && Operated.Asked.OfType<RemoteThreadSendParams>().Any(), "Nothing runs.");
        Guid thread = Guid.Parse(Operated.Asked.OfType<RemoteThreadSendParams>().Single().ThreadId);

        await Main.OtherProjects.CloseAsync();
        await sending.WaitAsync(TestLimits.Hang);
        Assert.That(Operated.GetThread(thread).State, Is.EqualTo(RemoteAgentState.Working));

        // It is still at it when the project is opened again.
        SyncedWindow.List.Open(SyncedWindow.GetItem(Trip, isElsewhere: true));
        await UntilOpenAsync();
        await Agents.SelectThreadAsync(Agents.Threads.Single(known => known.Id == thread));
        await SyncedWindow.UntilAsync(() => Agents.IsRunning, "The turn does not show.");
        await UntilTextsAsync("> Cut the clips");
        await Agents.StopAsync();
        await SyncedWindow.UntilAsync(() => !Agents.IsRunning, "The turn does not stop.");
        Assert.Multiple(() =>
        {
            Assert.That(Operated.GetThread(thread).State, Is.EqualTo(RemoteAgentState.Idle));
            Assert.That(_window.Notifications.All.Where(notice => notice.Title.StartsWith("Cut", StringComparison.Ordinal)), Is.Empty, "Nobody is told of what the user has done.");
        });
    }

    // It has begun over there by then.
    [AvaloniaTest]
    public async Task A_turn_stops_also_before_the_answer_to_its_message_is_here()
    {
        await OpenAsync();
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Studio.HoldAnswer = method => method == RemoteThreadWriteMethods.Send ? answer.Task : Task.CompletedTask;
        Agents.Prompt = "Cut the clips";
        Task sending = Agents.SendAsync();
        await SyncedWindow.UntilAsync(() => Operated.Asked.OfType<RemoteThreadSendParams>().Any(), "Nothing was sent.");
        Guid thread = Guid.Parse(Operated.Asked.OfType<RemoteThreadSendParams>().Single().ThreadId);

        await Agents.StopAsync();
        await sending.WaitAsync(TestLimits.Hang);
        await SyncedWindow.UntilAsync(() => Operated.GetThread(thread).State == RemoteAgentState.Idle, "It goes on over there.");
        await SyncedWindow.UntilAsync(() => !Agents.IsRunning, "The turn does not stop.");
        answer.SetResult();
    }

    // One that the other computer does not take, and one that goes wrong over there.
    [AvaloniaTest]
    public async Task What_goes_wrong_over_there_shows_here()
    {
        await OpenAsync();
        Studio.Hold = method => method == RemoteThreadWriteMethods.Send
            ? throw new RemoteRpcException(RemoteErrorCodes.ThreadBusy, "The thread is busy.") : Task.CompletedTask;
        Agents.Prompt = "Cut the clips";
        await Agents.SendAsync().WaitAsync(TestLimits.Hang);
        await SyncedWindow.UntilAsync(() => !Agents.IsRunning && Agents.Diagnostic is not null, "Nothing tells that the thread is busy.");
        Assert.Multiple(() =>
        {
            Assert.That(Agents.Diagnostic!.Issue.RawMessage, Is.EqualTo(AgentStrings.ThreadBusy));
            Assert.That(Agents.QueuedMessages.Select(message => message.Text), Is.EqualTo(new[] { "Cut the clips" }), "It can be sent again.");
        });

        Studio.Hold = null;
        Agents.Prompt = "Cut them now";
        Task sending = Agents.SendAsync();
        await SyncedWindow.UntilAsync(() => Operated.Asked.OfType<RemoteThreadSendParams>().Any(), "Nothing was sent.");
        Guid thread = Guid.Parse(Operated.Asked.OfType<RemoteThreadSendParams>().Single().ThreadId);
        // Also what only a newer Beutl knows, which this one passes over.
        Operated.TellUnknown(thread);
        Operated.SetState(thread, RemoteAgentState.Idle);
        Operated.Tell(new AgentTurnFailed(thread, Operated.GetTurn(thread), DateTimeOffset.UtcNow, "The model is overloaded."));
        await sending.WaitAsync(TestLimits.Hang);
        await SyncedWindow.UntilAsync(
            () => Agents.Timeline.OfType<AgentNoticeItem>().Any(notice => notice.Message == "The model is overloaded."), "Nothing tells what went wrong.");
        Assert.That(Agents.IsRunning, Is.False);
    }

    // Its user installs it, and nothing tells of that.
    [AvaloniaTest]
    public async Task An_agent_that_is_missing_over_there_is_looked_for_again()
    {
        await ListAsync();
        RemoteAgentProviders providers = Operated.Providers;
        Operated.Providers = providers with { Providers = [providers.Providers[0] with { IsAvailable = false }] };
        SyncedWindow.List.Open(SyncedWindow.GetItem(Trip, isElsewhere: true));
        await UntilOpenAsync();
        await SyncedWindow.UntilAsync(() => Agents.Diagnostic is not null, "Nothing tells that the agent is missing.");
        HeadlessTestHelpers.Render(2);
        AgentDiagnosticCard card = _window.Window.GetVisualDescendants().OfType<AgentDiagnosticCard>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(Agents.Diagnostic!.Description, Is.EqualTo(string.Format(AgentStrings.DiagnosticElsewhere, StudioName)));
            Assert.That(card.FindControl<Button>("OpenDiagnosticSettings")!.IsEffectivelyVisible, Is.False, "Those are of this computer.");
            Assert.That(card.FindControl<Button>("RecheckDiagnostic")!.IsEffectivelyVisible, Is.True);
        });

        await Agents.RecheckDiagnosticAsync();
        Assert.That(Agents.Diagnostic, Is.Not.Null);
        Operated.Providers = providers;
        await Agents.RecheckDiagnosticAsync();
        Assert.That(Agents.Diagnostic, Is.Null);
        Agents.Prompt = "Cut the clips";
        Assert.That(Agents.CanSend, Is.True);
    }

    // Both are told while the history of the thread is still on its way over.
    [AvaloniaTest]
    public async Task A_suggestion_shows_exactly_when_nothing_told_after_it_has_ended_it()
    {
        IProperty<bool> suggests = TestShell.Configuration.AiAgentConfig.SuggestNextMessage;
        using var _ = Disposable.Create(() => suggests.Value = false);
        suggests.Value = true;
        RecentProjectItem item = await ListAsync();
        var cases = new List<(string Ending, bool WhileReading, bool Fresh, Guid Thread, Guid Turn, string OldText, string Marker)>();
        foreach (string ending in new[] { "rewind", "turn", "provider", "context" })
            foreach (bool whileReading in new[] { false, true })
                foreach (bool fresh in new[] { false, true })
                {
                    string combination = $"ending={ending}, whileReading={whileReading}, fresh={fresh}";
                    Guid turn = Guid.NewGuid();
                    string oldText = $"Old turn ({combination})";
                    (Guid thread, Guid _) = AddTurn(oldText, turn);
                    cases.Add((ending, whileReading, fresh, thread, turn, oldText, $"Settled ({combination})"));
                }
        Guid scratch = Operated.AddThread("Scratch");
        SyncedWindow.List.Open(item);
        await UntilOpenAsync();
        await SyncedWindow.UntilAsync(() => Agents.SelectedThreadId == scratch, "The scratch thread is not shown.");

        foreach (var c in cases)
        {
            string combination = $"ending={c.Ending}, whileReading={c.WhileReading}, fresh={c.Fresh}";
            AgentTabViewModel before = Agents;
            int subscribesBefore = Operated.SubscribeCount;

            void Tell()
            {
                Operated.Tell(new AgentNextMessagePredicted(c.Thread, c.Turn, DateTimeOffset.UtcNow, "Play it"));
                switch (c.Ending)
                {
                    case "rewind":
                        Operated.Rewind(c.Thread, c.Turn);
                        break;
                    case "turn":
                        Guid next = Guid.NewGuid();
                        Operated.Tell(new AgentTurnStarted(c.Thread, next, DateTimeOffset.UtcNow));
                        Operated.Tell(new AgentTurnCompleted(c.Thread, next, DateTimeOffset.UtcNow));
                        break;
                    case "provider":
                        Operated.Tell(new AgentThreadProviderChanged(c.Thread, null, DateTimeOffset.UtcNow, "claude-code", "codex"));
                        break;
                    default:
                        Operated.Tell(new AgentContextCleared(c.Thread, null, DateTimeOffset.UtcNow));
                        break;
                }
                if (c.Fresh)
                    Operated.Tell(new AgentNextMessagePredicted(c.Thread, c.Turn, DateTimeOffset.UtcNow, "Fresh"));
                Operated.Tell(new AgentErrorNotice(c.Thread, null, DateTimeOffset.UtcNow, c.Marker));
            }

            if (c.WhileReading)
            {
                await SelectWhileHistoryIsReadAsync(c.Thread, Tell);
            }
            else
            {
                await Agents.SelectThreadAsync(Agents.Threads.Single(known => known.Id == c.Thread));
                await SyncedWindow.UntilAsync(
                    () => Agents.SelectedThreadId == c.Thread && Agents.Timeline.OfType<AgentUserItem>().Any(user => user.Text == c.OldText),
                    $"The thread does not show: {combination}");
                Tell();
            }

            string? expected = c.Fresh ? "Fresh" : null;
            int expectedSubscribes = subscribesBefore + (c.Ending == "rewind" ? 2 : 1);
            await SyncedWindow.UntilAsync(
                () => Agents.Timeline.OfType<AgentNoticeItem>().Any(notice => notice.Message == c.Marker)
                      && Operated.SubscribeCount == expectedSubscribes
                      && Agents.PredictedMessage == expected
                      && (c.Ending != "rewind" || (Agents != before && Agents.Timeline.All(item => item.TurnId != c.Turn))),
                $"The suggestion does not follow the rule: {combination} (predicted {Agents.PredictedMessage ?? "none"}, subscribes {Operated.SubscribeCount} of {expectedSubscribes}).");
            Assert.Multiple(() =>
            {
                Assert.That(Agents.PredictedMessage, Is.EqualTo(expected), combination);
                if (c.Ending == "rewind")
                    Assert.That(Agents.Timeline.Any(item => item.TurnId == c.Turn), Is.False, combination);
            });
        }
    }

    [AvaloniaTest]
    public async Task A_rewind_while_the_thread_is_being_read_reloads_it_once_without_overlap()
    {
        RecentProjectItem item = await ListAsync();
        (Guid thread, Guid turn) = AddTurn("Old turn");
        int subscribesBefore = Operated.SubscribeCount;
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Studio.Hold = method =>
        {
            if (method != RemoteThreadMethods.History)
                return Task.CompletedTask;
            reading.TrySetResult();
            return release.Task;
        };
        SyncedWindow.List.Open(item);
        await reading.Task.WaitAsync(TestLimits.Hang);
        Operated.Tell(new AgentNextMessagePredicted(thread, turn, DateTimeOffset.UtcNow, "Play it"));
        Operated.Rewind(thread, turn);
        HeadlessTestHelpers.Render(2);
        Assert.That(Operated.SubscribeCount, Is.EqualTo(subscribesBefore + 1), "The rewind waits for the initialization in progress.");
        release.SetResult();
        Studio.Hold = null;
        await UntilOpenAsync();
        await SyncedWindow.UntilAsync(
            () => Operated.SubscribeCount >= subscribesBefore + 2
                  && Agents.SelectedThreadId == thread
                  && Agents.Timeline.All(item => item.TurnId != turn)
                  && Agents.PredictedMessage is null,
            "The rewind does not read the thread again without its turn or suggestion.");
        Assert.That(Operated.SubscribeCount, Is.EqualTo(subscribesBefore + 2), "One rewind starts one read.");
    }

    [AvaloniaTest]
    public async Task Background_work_and_prediction_told_while_the_thread_is_read_show()
    {
        IProperty<bool> suggests = TestShell.Configuration.AiAgentConfig.SuggestNextMessage;
        using var _ = Disposable.Create(() => suggests.Value = false);
        suggests.Value = true;
        RecentProjectItem item = await ListAsync();
        (Guid thread, Guid turn) = AddBackgroundTurn("Render the clip");
        await OpenWhileHistoryIsReadAsync(item, () =>
        {
            Operated.Tell(new AgentBackgroundWorkChanged(thread, null, DateTimeOffset.UtcNow,
                [new AgentBackgroundCall(turn, "render")], WaitsForTurn: false));
            Operated.Tell(new AgentNextMessagePredicted(thread, turn, DateTimeOffset.UtcNow, "Play it"));
            return Task.CompletedTask;
        });

        await SyncedWindow.UntilAsync(() => Agents.BackgroundCommands.IsRunning, "The command does not show.");
        await SyncedWindow.UntilAsync(() => Agents.PredictedMessage == "Play it", "The next message is not offered.");
        AgentToolItem command = Agents.BackgroundCommands.Items.Single();
        Assert.Multiple(() =>
        {
            Assert.That(Agents.HasBackgroundWork, Is.True);
            Assert.That(command.CanStop, Is.True);
        });
    }

    [AvaloniaTest]
    public async Task A_prediction_that_a_turn_replaces_while_the_thread_is_read_is_not_shown()
    {
        RecentProjectItem item = await ListAsync();
        (Guid thread, Guid turn) = AddTurn("Render the clip");
        Guid next = Guid.NewGuid();
        await OpenWhileHistoryIsReadAsync(item, () =>
        {
            Operated.Tell(new AgentNextMessagePredicted(thread, turn, DateTimeOffset.UtcNow, "Play it"));
            Operated.Begin(thread, next, "Make it red");
            return Task.CompletedTask;
        });

        await SyncedWindow.UntilAsync(() => Agents.IsRunning, "The turn does not show.");
        Assert.That(Agents.PredictedMessage, Is.Null);
        Operated.Finish(thread, "Done.");
        await SyncedWindow.UntilAsync(() => !Agents.IsRunning, "The turn does not end.");
    }

    [AvaloniaTest]
    public async Task Background_work_that_ended_while_the_thread_was_read_is_not_shown_as_running()
    {
        RecentProjectItem item = await ListAsync();
        (Guid thread, Guid turn) = AddBackgroundTurn("Render the clip");
        await OpenWhileHistoryIsReadAsync(item, () =>
        {
            Operated.Tell(new AgentBackgroundWorkChanged(thread, null, DateTimeOffset.UtcNow,
                [new AgentBackgroundCall(turn, "render")], WaitsForTurn: false));
            Operated.Tell(new AgentBackgroundWorkChanged(thread, null, DateTimeOffset.UtcNow, [], WaitsForTurn: false));
            return Task.CompletedTask;
        });

        AgentToolItem tool = Agents.Timeline.OfType<AgentToolItem>().Single(item => item.ToolCallId == "render");
        Assert.Multiple(() =>
        {
            Assert.That(Agents.BackgroundCommands.IsRunning, Is.False);
            Assert.That((tool.IsInProgress, tool.CanStop), Is.EqualTo((false, false)));
        });
    }

    [AvaloniaTest]
    [TestCase("context")]
    [TestCase("provider")]
    public async Task A_prediction_goes_when_the_context_is_cleared_or_the_provider_changes(string change)
    {
        IProperty<bool> suggests = TestShell.Configuration.AiAgentConfig.SuggestNextMessage;
        using var _ = Disposable.Create(() => suggests.Value = false);
        suggests.Value = true;
        RecentProjectItem item = await ListAsync();
        (Guid thread, Guid turn) = AddTurn("Render the clip");
        SyncedWindow.List.Open(item);
        await UntilOpenAsync();
        await SyncedWindow.UntilAsync(() => Agents.SelectedThreadId == thread, "The thread is not shown.");

        Operated.Tell(new AgentNextMessagePredicted(thread, turn, DateTimeOffset.UtcNow, "Play it"));
        await SyncedWindow.UntilAsync(() => Agents.PredictedMessage == "Play it", "The next message is not offered.");
        var changes = new System.Collections.Concurrent.ConcurrentQueue<string>();
        Agents.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null)
                changes.Enqueue(e.PropertyName);
        };
        Operated.Tell(change == "context"
            ? new AgentContextCleared(thread, null, DateTimeOffset.UtcNow)
            : new AgentThreadProviderChanged(thread, null, DateTimeOffset.UtcNow, "claude-code", "codex"));

        await SyncedWindow.UntilAsync(() => Agents.PredictedMessage is null, "The next message stays.");
        await SyncedWindow.UntilAsync(() => changes.Contains(nameof(AgentTabViewModel.PredictedMessage)),
            "The screen is not told that the next message went.");
    }

    [AvaloniaTest]
    public async Task Stopping_a_command_of_an_older_computer_stops_the_turn_instead()
    {
        RecentProjectItem item = await ListAsync();
        Operated.HasBackground = false;
        await Studio.StopAsync();
        await Studio.StartAsync();
        await SyncedWindow.UntilAsync(() => !SyncedWindow.GetItem(Trip, isElsewhere: true).IsAway.Value, "The studio is not there.");
        SyncedWindow.List.Open(item);
        await UntilOpenAsync();

        Agents.Prompt = "Render the clip";
        Task sending = Agents.SendAsync();
        await SyncedWindow.UntilAsync(() => Operated.Asked.OfType<RemoteThreadSendParams>().Any(), "Nothing was sent.");
        Guid thread = Guid.Parse(Operated.Asked.OfType<RemoteThreadSendParams>().Single().ThreadId);
        Guid turn = Operated.GetTurn(thread);
        await SyncedWindow.UntilAsync(() => Agents.IsRunning, "The turn does not show.");
        Operated.Tell(new AgentToolCallStarted(thread, turn, DateTimeOffset.UtcNow, "render", "Bash", IsBackground: true));
        AgentToolItem? tool = null;
        await SyncedWindow.UntilAsync(
            () => (tool = Agents.Timeline.OfType<AgentToolItem>().SingleOrDefault(item => item.ToolCallId == "render")) is { CanStop: true },
            "The command cannot be stopped.");
        await tool!.StopAsync();
        await SyncedWindow.UntilAsync(() => !Agents.IsRunning, "The turn does not stop.");
        await sending.WaitAsync(TestLimits.Hang);

        Assert.Multiple(() =>
        {
            Assert.That(Operated.Asked.OfType<RemoteThreadBackgroundStopParams>(), Is.Empty, "An older computer gets no stop request.");
            Assert.That(Operated.Asked.OfType<RemoteThreadParams>().Select(asked => asked.ThreadId),
                Is.EqualTo(new[] { thread.ToString("D") }), "The turn is stopped instead.");
            Assert.That(Operated.GetThread(thread).State, Is.EqualTo(RemoteAgentState.Idle));
        });
    }

    [AvaloniaTest]
    [TestCase(RemoteBackgroundStopResult.Requested)]
    [TestCase(RemoteBackgroundStopResult.Unsupported)]
    [TestCase(RemoteBackgroundStopResult.Unavailable)]
    public async Task What_the_other_computer_answers_to_a_stop_decides_whether_the_turn_goes_on(RemoteBackgroundStopResult answer)
    {
        await OpenAsync();
        Operated.StopAnswer = answer;
        Agents.Prompt = "Render the clip";
        Task sending = Agents.SendAsync();
        await SyncedWindow.UntilAsync(() => Operated.Asked.OfType<RemoteThreadSendParams>().Any(), "Nothing was sent.");
        Guid thread = Guid.Parse(Operated.Asked.OfType<RemoteThreadSendParams>().Single().ThreadId);
        Guid turn = Operated.GetTurn(thread);
        await SyncedWindow.UntilAsync(() => Agents.IsRunning, "The turn does not show.");
        Operated.Tell(new AgentToolCallStarted(thread, turn, DateTimeOffset.UtcNow, "render", "Bash", IsBackground: true));
        AgentToolItem? command = null;
        await SyncedWindow.UntilAsync(
            () => (command = Agents.Timeline.OfType<AgentToolItem>().SingleOrDefault(item => item.ToolCallId == "render")) is { CanStop: true },
            "The command cannot be stopped.");

        await command!.StopAsync().WaitAsync(TestLimits.Hang);

        Assert.That(Operated.Asked.OfType<RemoteThreadBackgroundStopParams>(),
            Is.EqualTo(new[] { new RemoteThreadBackgroundStopParams(Operated.Id, thread.ToString("D"), turn.ToString("D"), "render") }));
        // Only a computer whose agent cannot stop the command alone has the whole turn stopped.
        if (answer == RemoteBackgroundStopResult.Unsupported)
        {
            await SyncedWindow.UntilAsync(() => !Agents.IsRunning, "The turn does not stop.");
            await sending.WaitAsync(TestLimits.Hang);
            Assert.That(Operated.Asked.OfType<RemoteThreadParams>().Select(asked => asked.ThreadId), Is.EqualTo(new[] { thread.ToString("D") }));
        }
        else
        {
            Assert.Multiple(() =>
            {
                Assert.That((Agents.IsRunning, Agents.CanStop), Is.EqualTo((true, true)), "The turn goes on.");
                Assert.That(command.CanStop, Is.True, "It can be asked again.");
                Assert.That(Operated.Asked.OfType<RemoteThreadParams>(), Is.Empty);
            });
            Operated.Finish(thread, "Done.");
            await sending.WaitAsync(TestLimits.Hang);
        }
    }

    // Over there a rewind takes back a turn and every later one. It names the last turn that remains, and none when no turn does. A thread that
    // is being read here loses the same turns, and a turn that runs goes on unless it is one of them.
    [AvaloniaTest]
    public async Task A_rewind_told_while_the_history_is_read_takes_back_its_turns_here()
    {
        await using OtherProjectSession session = await OpenSessionAsync();
        using var runtime = new OtherProjectAgentRuntime(session, "trip.bep");
        var started = new ConcurrentQueue<(Guid Thread, Guid Turn)>();
        runtime.TurnStartedElsewhere += (_, thread, turn) => started.Enqueue((thread, turn));
        var rewinds = new ConcurrentQueue<Guid>();
        runtime.Rewound += rewinds.Enqueue;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach (string position in new[] { "start", "middle", "end", "unknown", "unseen", "gone" })
            foreach (bool namesWhatRemains in new[] { true, false })
                foreach (string activity in new[] { "idle", "runs", "begins" })
                {
                    // "gone": the other computer had taken them back before it read the history, so none of them can run.
                    if (position == "gone" && activity == "runs") continue;

                    string combination = $"position={position}, namesWhatRemains={namesWhatRemains}, activity={activity}";
                    Guid[] turns = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];
                    Guid[] read = position == "gone" ? [] : turns;
                    Guid thread = Operated.AddThread("Titles");
                    var notice = new AgentErrorNotice(thread, null, now, "Of the thread");
                    Operated.Tell(notice);
                    AgentTimelineEvent[] stored = [.. read.SelectMany(turn => StoredTurn(thread, turn, isOver: activity != "runs" || turn != turns[2]))];
                    foreach (AgentTimelineEvent entry in stored) Operated.Tell(entry);
                    if (activity == "runs") Operated.SetState(thread, RemoteAgentState.Working);

                    // The turn that is taken back, the last one that remains as the other computer names it, and how many of those read remain.
                    (Guid rewound, Guid? through, int remaining) = position switch
                    {
                        // The one before it is older than what is read here.
                        "start" => (turns[0], (Guid?)Guid.NewGuid(), 0),
                        "middle" => (turns[1], turns[0], 1),
                        "end" => (turns[2], turns[1], 2),
                        // Begun after the history was read.
                        "unknown" => (Guid.NewGuid(), turns[2], 3),
                        // It came after the first one, and none of what is read here is of it.
                        "unseen" => (Guid.NewGuid(), turns[0], 1),
                        _ => (turns[1], turns[0], 0),
                    };
                    // One that names none is taken at its word: no turn remains.
                    if (!namesWhatRemains) (through, remaining) = (null, 0);
                    Guid next = Guid.NewGuid();
                    // What a command of the first turn came to, and a notice of the thread that is older than the turn taken back.
                    var late = new AgentToolCallCompleted(thread, turns[0], now, "render", AgentToolStatus.Completed);
                    var noticed = new AgentErrorNotice(thread, null, now, "Told");
                    AgentTimelineEvent[] begun = [new AgentUserMessage(thread, next, now, "Again"), new AgentTurnStarted(thread, next, now)];
                    var again = new AgentBackgroundCall(next, "again");

                    IReadOnlyList<AgentTimelineEvent> history = await LoadWhileHistoryIsReadAsync(runtime, thread, () =>
                    {
                        Operated.Tell(new AgentBackgroundWorkChanged(thread, null, now, [new AgentBackgroundCall(turns[0], "render")], WaitsForTurn: false));
                        Operated.Tell(new AgentNextMessagePredicted(thread, turns[2], now, "Play it"));
                        if (position != "gone") Operated.Tell(late);
                        if (position == "unknown") Operated.Tell(noticed);
                        Operated.TellRewound(new RemoteThreadRewound(thread.ToString("D"), rewound.ToString("D"), through?.ToString("D")));
                        if (activity == "begins")
                        {
                            foreach (AgentTimelineEvent entry in begun) Operated.Tell(entry);
                            Operated.Tell(new AgentBackgroundWorkChanged(thread, null, now, [again], WaitsForTurn: false));
                        }
                    });

                    Guid[] left = [.. read.Take(remaining)];
                    Guid? running = activity == "begins" ? next : activity == "runs" && left.Contains(turns[2]) ? turns[2] : null;
                    var expected = new List<AgentTimelineEvent> { notice };
                    expected.AddRange(stored.Where(entry => left.Contains(entry.TurnId!.Value) && entry.TurnId != running));
                    if (left.Contains(turns[0])) expected.Add(late);
                    if (position == "unknown") expected.Add(noticed);
                    Assert.Multiple(() =>
                    {
                        Assert.That(history, Is.EqualTo(expected), combination);
                        Assert.That(started.Where(known => known.Thread == thread),
                            Is.EqualTo(running is { } turn ? new[] { (thread, turn) } : []), combination);
                        Assert.That(rewinds.Count(known => known == thread), Is.EqualTo(1), combination);
                        // The rewind ends the commands and the suggestion. A command told after it shows.
                        Assert.That(runtime.GetPredictedMessage(thread), Is.Null, combination);
                        Assert.That(runtime.GetBackgroundWork(thread)?.Running, Is.EqualTo(activity == "begins" ? new[] { again } : null), combination);
                    });
                    if (running is { } going)
                    {
                        AgentTimelineEvent[] heard = await FollowTurnAsync(runtime, thread, going);
                        Assert.That(heard.SkipLast(1), Is.EqualTo(activity == "begins" ? begun : stored.Where(entry => entry.TurnId == going)), combination);
                        Assert.That(heard.LastOrDefault(), Is.InstanceOf<AgentTurnCompleted>(), combination);
                    }
                }
    }

    // What another computer says of a rewind without saying which turns it took back.
    [AvaloniaTest]
    public async Task A_rewind_that_cannot_be_read_changes_nothing()
    {
        await using OtherProjectSession session = await OpenSessionAsync();
        using var runtime = new OtherProjectAgentRuntime(session, "trip.bep");
        (Guid thread, Guid turn) = AddTurn("Render the clip");
        await runtime.LoadTimelineAsync("trip.bep", thread).WaitAsync(TestLimits.Hang);
        var told = new ConcurrentQueue<AgentTimelineEvent>();
        runtime.BackgroundEventReceived += (_, entry) => told.Enqueue(entry);
        var rewinds = new ConcurrentQueue<Guid>();
        runtime.Rewound += rewinds.Enqueue;
        var call = new AgentBackgroundCall(turn, "render");
        Operated.Tell(new AgentBackgroundWorkChanged(thread, null, DateTimeOffset.UtcNow, [call], WaitsForTurn: false));
        Operated.Tell(new AgentNextMessagePredicted(thread, turn, DateTimeOffset.UtcNow, "Play it"));

        string id = thread.ToString("D"), last = turn.ToString("D");
        Operated.TellRewound(null);
        Operated.TellRewound(new RemoteThreadRewound("no thread", last));
        Operated.TellRewound(new RemoteThreadRewound(id, "no turn"));
        Operated.TellRewound(new RemoteThreadRewound(id, last, "no turn"));
        Operated.Tell(new AgentErrorNotice(thread, null, DateTimeOffset.UtcNow, "Settled"));
        await SyncedWindow.UntilAsync(() => told.OfType<AgentErrorNotice>().Any(), "What follows them is not told.");

        Assert.Multiple(() =>
        {
            Assert.That(rewinds, Is.Empty, "Nothing is read again.");
            Assert.That(runtime.GetPredictedMessage(thread), Is.EqualTo("Play it"));
            Assert.That(runtime.GetBackgroundWork(thread)?.Running, Is.EqualTo(new[] { call }));
        });
    }

    // Neither is stored over there, so what a history holds of them says nothing of now.
    [AvaloniaTest]
    public async Task Background_work_and_suggestions_in_a_history_are_left_out()
    {
        await using OtherProjectSession session = await OpenSessionAsync();
        using var runtime = new OtherProjectAgentRuntime(session, "trip.bep");
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Guid earlier = Guid.NewGuid(), last = Guid.NewGuid();
        Guid thread = Operated.AddThread("Titles", "claude-code",
            id => new AgentTurnStarted(id, earlier, now),
            id => new AgentBackgroundWorkChanged(id, null, now, [new AgentBackgroundCall(earlier, "render")], WaitsForTurn: false),
            id => new AgentNextMessagePredicted(id, earlier, now, "Play it"),
            id => new AgentTurnCompleted(id, earlier, now),
            id => new AgentTurnStarted(id, last, now),
            id => new AgentTurnCompleted(id, last, now));

        IReadOnlyList<AgentTimelineEvent> history = await runtime.LoadTimelineAsync("trip.bep", thread).WaitAsync(TestLimits.Hang);

        Assert.Multiple(() =>
        {
            Assert.That(history.Select(entry => (entry.GetType(), entry.TurnId)), Is.EqualTo(new (Type, Guid?)[]
            {
                (typeof(AgentTurnStarted), earlier), (typeof(AgentTurnCompleted), earlier),
                (typeof(AgentTurnStarted), last), (typeof(AgentTurnCompleted), last),
            }));
            Assert.That(runtime.GetPredictedMessage(thread), Is.Null);
            Assert.That(runtime.GetBackgroundWork(thread), Is.Null);
        });
    }

    // The next turn can begin before the end of the one before is told. Whoever watches for turns or not is given the same.
    [AvaloniaTest]
    public async Task A_turn_that_begins_before_the_end_of_the_one_before_goes_on([Values] bool isWatched)
    {
        await using OtherProjectSession session = await OpenSessionAsync();
        using var runtime = new OtherProjectAgentRuntime(session, "trip.bep");
        var started = new ConcurrentQueue<Guid>();
        if (isWatched) runtime.TurnStartedElsewhere += (_, _, turn) => started.Enqueue(turn);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Guid earlier = Guid.NewGuid(), next = Guid.NewGuid();
        Guid thread = Operated.AddThread("Titles");
        AgentTimelineEvent[] stored = StoredTurn(thread, earlier, isOver: false);
        foreach (AgentTimelineEvent entry in stored) Operated.Tell(entry);
        Operated.SetState(thread, RemoteAgentState.Working);
        var end = new AgentTurnCompleted(thread, earlier, now);
        AgentTimelineEvent[] begun = [new AgentUserMessage(thread, next, now, "Make it red"), new AgentTurnStarted(thread, next, now)];

        IReadOnlyList<AgentTimelineEvent> history = await LoadWhileHistoryIsReadAsync(runtime, thread, () =>
        {
            foreach (AgentTimelineEvent entry in begun) Operated.Tell(entry);
            Operated.Tell(end);
        });

        Assert.Multiple(() =>
        {
            Assert.That(history, Is.EqualTo(stored.Append(end)), "Only the one that is over is read.");
            Assert.That(started, Is.EqualTo(isWatched ? new[] { next } : []));
        });
        AgentTimelineEvent[] heard = await FollowTurnAsync(runtime, thread, next);
        Assert.That(heard.SkipLast(1), Is.EqualTo(begun), "Whoever goes along with it hears what has happened in it.");
    }

    // Every end that Beutl tells names its turn. One that names none ends no turn, while one runs or once that one is over.
    [AvaloniaTest]
    public async Task An_end_that_names_no_turn_ends_none([Values] bool isAfterItsTurn)
    {
        await using OtherProjectSession session = await OpenSessionAsync();
        using var runtime = new OtherProjectAgentRuntime(session, "trip.bep");
        var started = new ConcurrentQueue<Guid>();
        runtime.TurnStartedElsewhere += (_, _, turn) => started.Enqueue(turn);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Guid turn = Guid.NewGuid();
        Guid thread = Operated.AddThread("Titles");
        AgentTimelineEvent[] stored = StoredTurn(thread, turn, isOver: false);
        foreach (AgentTimelineEvent entry in stored) Operated.Tell(entry);
        Operated.SetState(thread, RemoteAgentState.Working);
        var end = new AgentTurnCompleted(thread, turn, now);
        var nameless = new AgentTurnCompleted(thread, null, now);

        IReadOnlyList<AgentTimelineEvent> history = await LoadWhileHistoryIsReadAsync(runtime, thread, () =>
        {
            if (isAfterItsTurn) Operated.Tell(end);
            Operated.Tell(nameless);
        });

        Assert.Multiple(() =>
        {
            Assert.That(history, Is.EqualTo(isAfterItsTurn ? [.. stored, end, nameless] : new AgentTimelineEvent[] { nameless }));
            Assert.That(started, Is.EqualTo(isAfterItsTurn ? [] : new[] { turn }), "The turn goes on until its own end.");
        });
    }

    // A rewind that comes while the agents are read again has them read once more after that, unless the project is closed by then.
    [AvaloniaTest]
    public async Task Closing_while_the_agents_are_read_again_reads_them_no_more()
    {
        RecentProjectItem item = await ListAsync();
        (Guid thread, Guid turn) = AddTurn("Render the clip");
        SyncedWindow.List.Open(item);
        await UntilOpenAsync();
        await SyncedWindow.UntilAsync(() => Agents.SelectedThreadId == thread, "The thread is not shown.");
        OtherProjectViewModel shown = Shown!;
        AgentTabViewModel first = Agents;
        int subscribes = Operated.SubscribeCount;
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Studio.Hold = method =>
        {
            if (method != RemoteThreadMethods.History)
                return Task.CompletedTask;
            reading.TrySetResult();
            return release.Task;
        };
        using var closing = new SerialDisposable();
        try
        {
            // The rewind has the agents read again, and another one comes while that goes on. The timeline told after it shows it has arrived.
            Operated.Rewind(thread, turn);
            await reading.Task.WaitAsync(TestLimits.Hang);
            Operated.TellRewound(new RemoteThreadRewound(thread.ToString("D"), turn.ToString("D")));
            Operated.Show(Timeline(Operated.Id, Element("Heard", 0, 1)));
            await SyncedWindow.UntilAsync(
                () => shown.Timeline.Scene.Children.Any(element => element.Name.Value == "Heard"), "The timeline does not show what has changed.");
            // Its user closes it as soon as the agents have been read, which is before they are read once more.
            closing.Disposable = shown.Agents.Subscribe(tab =>
            {
                if (tab is not null && tab != first) _ = Main.OtherProjects.CloseAsync();
            });
        }
        finally
        {
            release.TrySetResult();
            Studio.Hold = null;
        }
        await SyncedWindow.UntilAsync(() => Shown is null && Operated.OpenCount == 0, "It is still open.");
        await Main.OtherProjects.CloseAsync().WaitAsync(TestLimits.Hang);

        Assert.Multiple(() =>
        {
            Assert.That(shown.Agents.Value, Is.Null);
            Assert.That(Operated.SubscribeCount, Is.EqualTo(subscribes + 1), "The thread is not read a third time.");
        });
    }

    // Helpers for threads whose turns are already in the history of the computer over there.
    private (Guid Thread, Guid Turn) AddTurn(string text, Guid? turnId = null)
    {
        Guid turn = turnId ?? Guid.NewGuid();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Guid thread = Operated.AddThread("Titles", "claude-code",
            id => new AgentTurnStarted(id, turn, now),
            id => new AgentUserMessage(id, turn, now, text),
            id => new AgentAssistantMessageCompleted(id, turn, now, "Done.", "1"),
            id => new AgentTurnCompleted(id, turn, now));
        return (thread, turn);
    }

    private (Guid Thread, Guid Turn) AddBackgroundTurn(string text)
    {
        Guid turn = Guid.NewGuid();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Guid thread = Operated.AddThread("Titles", "claude-code",
            id => new AgentTurnStarted(id, turn, now),
            id => new AgentUserMessage(id, turn, now, text),
            id => new AgentToolCallStarted(id, turn, now, "render", "Bash", IsBackground: true, BackgroundTitle: "Render the intro"),
            id => new AgentTurnCompleted(id, turn, now));
        return (thread, turn);
    }

    private async Task SelectWhileHistoryIsReadAsync(Guid thread, Action whileReading)
    {
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Studio.Hold = method =>
        {
            if (method != RemoteThreadMethods.History)
                return Task.CompletedTask;
            reading.TrySetResult();
            return release.Task;
        };
        Task selecting = Agents.SelectThreadAsync(Agents.Threads.Single(known => known.Id == thread));
        try
        {
            await reading.Task.WaitAsync(TestLimits.Hang);
            whileReading();
        }
        finally
        {
            release.TrySetResult();
            Studio.Hold = null;
        }
        await selecting.WaitAsync(TestLimits.Hang);
    }

    private async Task OpenWhileHistoryIsReadAsync(RecentProjectItem item, Func<Task> whileReading)
    {
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Studio.Hold = method =>
        {
            if (method != RemoteThreadMethods.History)
                return Task.CompletedTask;
            reading.TrySetResult();
            return release.Task;
        };
        SyncedWindow.List.Open(item);
        try
        {
            await reading.Task.WaitAsync(TestLimits.Hang);
            await whileReading();
        }
        finally
        {
            release.TrySetResult();
            Studio.Hold = null;
        }
        await UntilOpenAsync();
    }

    // A turn as it is stored over there, with its answer once it is over.
    private static AgentTimelineEvent[] StoredTurn(Guid thread, Guid turn, bool isOver)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        AgentTimelineEvent[] begun = [new AgentTurnStarted(thread, turn, now), new AgentUserMessage(thread, turn, now, "Render the clip")];
        return isOver
            ? [.. begun, new AgentAssistantMessageCompleted(thread, turn, now, "Done.", "1"), new AgentTurnCompleted(thread, turn, now)]
            : begun;
    }

    // The project of the studio as the window uses it, with no window on it.
    private async Task<OtherProjectSession> OpenSessionAsync()
    {
        RecentProjectItem item = await ListAsync();
        var session = new OtherProjectSession(_window.Laptop.Host, Studio.Key, StudioName, item.Project!);
        session.Open();
        await SyncedWindow.UntilAsync(() => session.State == OtherProjectState.Open, "The project does not open.");
        return session;
    }

    // The other computer has read the history when whileReading runs, and the history arrives here after what that tells.
    private async Task<IReadOnlyList<AgentTimelineEvent>> LoadWhileHistoryIsReadAsync(OtherProjectAgentRuntime runtime, Guid thread, Action whileReading)
    {
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Studio.HoldAnswer = method =>
        {
            if (method != RemoteThreadMethods.History)
                return Task.CompletedTask;
            read.TrySetResult();
            return release.Task;
        };
        Task<IReadOnlyList<AgentTimelineEvent>> loading = runtime.LoadTimelineAsync("trip.bep", thread);
        try
        {
            await read.Task.WaitAsync(TestLimits.Hang);
            whileReading();
        }
        finally
        {
            release.TrySetResult();
            Studio.HoldAnswer = null;
        }
        return await loading.WaitAsync(TestLimits.Hang);
    }

    // Goes along with a turn that runs over there until it is over, and returns what it hears of it.
    private async Task<AgentTimelineEvent[]> FollowTurnAsync(OtherProjectAgentRuntime runtime, Guid thread, Guid turn)
    {
        var heard = new ConcurrentQueue<AgentTimelineEvent>();
        Task<AgentTurnSummary> following = runtime.RunTurnAsync(
            new AgentTurnRequest(thread, turn, "") { IsContinuation = true },
            new AgentTurnCallbacks(
                heard.Enqueue,
                (_, _) => Task.FromResult(AgentPermissionDecision.RejectOnce),
                (_, _) => Task.FromResult<IReadOnlyDictionary<string, string[]>>(new Dictionary<string, string[]>())),
            CancellationToken.None);
        Operated.Tell(new AgentTurnCompleted(thread, turn, DateTimeOffset.UtcNow));
        await following.WaitAsync(TestLimits.Hang);
        return [.. heard];
    }

    // The commands that go on over there after a turn, and what the agent expects to be asked next.
    [AvaloniaTest]
    public async Task What_follows_a_turn_over_there_shows_here()
    {
        IProperty<bool> suggests = TestShell.Configuration.AiAgentConfig.SuggestNextMessage;
        using var _ = System.Reactive.Disposables.Disposable.Create(() => suggests.Value = false);
        suggests.Value = true;
        await OpenAsync();
        Agents.Prompt = "Render the clip";
        Task sending = Agents.SendAsync();
        await SyncedWindow.UntilAsync(() => Operated.Asked.OfType<RemoteThreadSendParams>().Any(), "Nothing was sent.");
        Guid thread = Guid.Parse(Operated.Asked.OfType<RemoteThreadSendParams>().Single().ThreadId), turn = Operated.GetTurn(thread);
        Operated.Tell(new AgentToolCallStarted(thread, turn, DateTimeOffset.UtcNow, "1", "Bash", IsBackground: true));
        Operated.Finish(thread, "It renders.");
        await sending.WaitAsync(TestLimits.Hang);

        Operated.Tell(new AgentBackgroundWorkChanged(thread, null, DateTimeOffset.UtcNow, [new AgentBackgroundCall(turn, "1")], WaitsForTurn: true));
        Operated.Tell(new AgentNextMessagePredicted(thread, turn, DateTimeOffset.UtcNow, "Play it"));
        await SyncedWindow.UntilAsync(() => Agents.PredictedMessage == "Play it", "The next message is not offered.");
        await SyncedWindow.UntilAsync(() => Agents.BackgroundCommands.IsRunning, "The command does not show.");
        Assert.That(Agents.IsRunning, Is.False, "The other computer goes on with it itself.");

        Operated.Tell(new AgentBackgroundWorkChanged(thread, null, DateTimeOffset.UtcNow, [], WaitsForTurn: false));
        await SyncedWindow.UntilAsync(() => !Agents.BackgroundCommands.IsRunning, "The command does not end.");
    }

    [AvaloniaTest]
    public async Task The_agent_the_model_and_the_permissions_change_over_there()
    {
        await ListAsync();
        Operated.Providers = new RemoteAgentProviders(
        [
            new RemoteAgentProvider("claude-code", "Claude Code", true,
                [new RemoteAgentModel("opus", "Claude Opus", [], IsDefault: true), new RemoteAgentModel("sonnet", "Claude Sonnet", ["low", "high"], "low")], "ClaudeCode"),
            new RemoteAgentProvider("codex", "Codex", true, [new RemoteAgentModel("gpt", "GPT", [], IsDefault: true)], "Codex"),
        ], "claude-code");
        Guid thread = Operated.AddThread("Titles");
        SyncedWindow.List.Open(SyncedWindow.GetItem(Trip, isElsewhere: true));
        await UntilOpenAsync();
        await Agents.SelectThreadAsync(Agents.Threads.Single(known => known.Id == thread));
        (string, string?, string?) Read() => (Operated.GetThread(thread).Provider, Operated.GetThread(thread).Model, Operated.GetThread(thread).ReasoningEffort);

        await Agents.SetPermissionModeAsync(Agents.PermissionModes.Single(choice => choice.Mode == AgentPermissionMode.Supervised));
        await Agents.OpenModelPickerAsync();
        await Agents.ChooseModelAsync(Agents.ModelRows.Single(row => row.Model.Id == "sonnet"));
        await Agents.ChooseEffortAsync(Agents.ModelEfforts.Single(row => row.Value == "high"));
        Assert.Multiple(() =>
        {
            Assert.That(Operated.GetThread(thread).PermissionMode, Is.EqualTo(RemotePermissionMode.Supervised));
            Assert.That(Agents.SelectedPermissionMode.Mode, Is.EqualTo(AgentPermissionMode.Supervised));
            Assert.That(Read(), Is.EqualTo(("claude-code", "sonnet", "high")));
            Assert.That(Agents.ShortModelName, Is.EqualTo("Claude Sonnet"));
        });

        await Agents.BrowseModelsAsync(Agents.ModelProviders.Single(row => row.Provider.Descriptor.Id == "codex").Provider);
        await Agents.ChooseModelAsync(Agents.ModelRows.Single(row => row.Model.Id == "gpt"));
        await Agents.ToggleCurrentArchiveAsync();
        Assert.Multiple(() =>
        {
            Assert.That(Read(), Is.EqualTo(("codex", "gpt", (string?)null)));
            Assert.That(Operated.GetThread(thread).IsArchived, Is.True);
        });
    }

    [AvaloniaTest]
    public async Task Threads_are_named_pinned_and_deleted_over_there()
    {
        await ListAsync();
        Guid thread = Operated.AddThread("Titles"), other = Operated.AddThread("Cuts");
        SyncedWindow.List.Open(SyncedWindow.GetItem(Trip, isElsewhere: true));
        await UntilOpenAsync();
        AgentThreadMetadata Find(Guid id) => Agents.Threads.Single(known => known.Id == id);
        await Agents.RenameThreadAsync(Find(thread), "Captions");
        await Agents.SetPinnedAsync(Find(thread));
        Assert.Multiple(() =>
        {
            Assert.That((Operated.GetThread(thread).Title, Operated.GetThread(thread).IsPinned), Is.EqualTo(("Captions", true)));
            Assert.That((Find(thread).Title, Find(thread).IsPinned), Is.EqualTo(("Captions", true)));
        });

        await Agents.DeleteThreadAsync(Find(other));
        Assert.Multiple(() =>
        {
            Assert.That(Operated.Asked.OfType<RemoteThreadParams>().Select(asked => asked.ThreadId), Is.EqualTo(new[] { other.ToString("D") }));
            Assert.That(Agents.Threads.Select(known => known.Id), Is.EqualTo(new[] { thread }));
        });
    }

    [AvaloniaTest]
    public async Task It_stays_while_the_other_computer_is_away_and_goes_on_once_it_is_back()
    {
        await OpenAsync(TimeSpan.FromSeconds(1));
        Agents.Prompt = "Make a title";
        _ = Agents.SendAsync();
        await SyncedWindow.UntilAsync(() => Operated.Asked.OfType<RemoteThreadSendParams>().Any(), "Nothing was sent.");
        Guid thread = Guid.Parse(Operated.Asked.OfType<RemoteThreadSendParams>().Single().ThreadId);
        await UntilTextsAsync("> Make a title");

        await Studio.StopAsync();
        await SyncedWindow.UntilAsync(() => Shown!.State.Value == OtherProjectState.Offline, "Nothing tells that the computer is away.");
        Assert.Multiple(() =>
        {
            Assert.That(Shown!.Notice.Value, Is.EqualTo(new OtherProjectNotice(
                string.Format(SyncStrings.Offline_Last, StudioName), FluentIcons.Common.Icon.PlugDisconnected, IsCaution: true)));
            Assert.That(Shown.HasFailed.Value, Is.False);
            Assert.That(ReadTexts(), Is.EqualTo(new[] { "> Make a title" }));
            Assert.That(Agents.IsReachable, Is.False);
            Assert.That(Agents.CanStop, Is.False);
            Assert.That(Agents.CanManage, Is.False);
            Assert.That(Shown.Timeline.Scene.Children, Has.Count.EqualTo(2));
        });

        Agents.Prompt = "Make it red";
        Operated.Finish(thread, "There is one.");
        await Studio.StartAsync();
        await SyncedWindow.UntilAsync(() => Shown!.State.Value == OtherProjectState.Open && ReadTexts().Length == 2, "It does not go on.");
        await UntilTextsAsync("> Make a title", "There is one.");
        Assert.Multiple(() =>
        {
            Assert.That(Agents.SelectedThreadId, Is.EqualTo(thread));
            Assert.That(Agents.IsRunning, Is.False);
            Assert.That(Agents.Prompt, Is.EqualTo("Make it red"), "What was written meanwhile is kept.");
            Assert.That(Agents.CanSend, Is.True);
        });
    }

    private string[] SentTexts => [.. Operated.Asked.OfType<RemoteThreadSendParams>().Select(sent => sent.Text)];

    private static string[] WaitingTexts => [.. Agents.QueuedMessages.Select(message => message.Text)];

    // A message shows as soon as it is on its way. The agent has begun with it when the studio has answered.
    private Task UntilSentAsync(int count) => SyncedWindow.UntilAsync(
        () => Studio.Answered.Count(method => method == RemoteThreadWriteMethods.Send) == count, $"The agent does not get message {count}.");

    // The studio is away for so long that the project has to be opened anew. So many messages wait until then.
    private async Task LeaveAndComeBackAsync(int waiting, Action meanwhile)
    {
        AgentTabViewModel before = Agents;
        await Studio.StopAsync();
        await SyncedWindow.UntilAsync(
            () => Shown!.State.Value == OtherProjectState.Offline && before.QueuedMessages.Count == waiting, "Nothing tells that the computer is away.");
        meanwhile();
        await Studio.StartAsync();
        await SyncedWindow.UntilAsync(() => Shown!.State.Value == OtherProjectState.Open && Agents != before, "It does not go on.");
    }

    // They wait for a turn, which goes on while the studio is away, or ends meanwhile.
    [AvaloniaTest]
    public async Task Messages_that_wait_stay_when_the_other_computer_was_away([Values] AgentTurnStatus turn)
    {
        await OpenAsync(TimeSpan.FromSeconds(1));
        Agents.Prompt = "Make a title";
        _ = Agents.SendAsync();
        await UntilSentAsync(1);
        Guid thread = Agents.SelectedThreadId!.Value;
        foreach (string text in new[] { "Make it red", "Make it larger" })
        {
            Agents.Prompt = text;
            await Agents.SendAsync();
        }

        Assert.That(WaitingTexts, Is.EqualTo(new[] { "Make it red", "Make it larger" }));
        await LeaveAndComeBackAsync(waiting: 2, () =>
        {
            if (turn == AgentTurnStatus.Running) return;

            Operated.SetState(thread, RemoteAgentState.Idle);
            Operated.Tell(turn switch
            {
                AgentTurnStatus.Completed => new AgentTurnCompleted(thread, Operated.GetTurn(thread), DateTimeOffset.UtcNow),
                AgentTurnStatus.Failed => new AgentTurnFailed(thread, Operated.GetTurn(thread), DateTimeOffset.UtcNow, "The limit is reached."),
                _ => new AgentTurnCancelled(thread, Operated.GetTurn(thread), DateTimeOffset.UtcNow),
            });
        });
        switch (turn)
        {
            case AgentTurnStatus.Running:
                await SyncedWindow.UntilAsync(() => Agents.IsRunning, "The turn does not show.");
                Assert.That(WaitingTexts, Is.EqualTo(new[] { "Make it red", "Make it larger" }));
                Operated.Finish(thread, "There is one.");
                break;
            case AgentTurnStatus.Failed or AgentTurnStatus.Cancelled:
                // As always after such an end, it is up to the user.
                Assert.That((Agents.IsRunning, SentTexts.Length), Is.EqualTo((false, 1)));
                Assert.That(WaitingTexts, Is.EqualTo(new[] { "Make it red", "Make it larger" }));
                _ = Agents.PromoteQueuedMessageAsync(Agents.QueuedMessages[0]);
                break;
        }

        await UntilSentAsync(2);
        Operated.Finish(thread, "It is red.");
        await UntilSentAsync(3);
        Operated.Finish(thread, "It is larger.");
        await SyncedWindow.UntilAsync(() => !Agents.IsRunning, "The turn does not end.");
        Assert.That(ReadTexts()[^4..], Is.EqualTo(new[] { "> Make it red", "It is red.", "> Make it larger", "It is larger." }));
        Assert.That(SentTexts, Is.EqualTo(new[] { "Make a title", "Make it red", "Make it larger" }));
        Assert.That(WaitingTexts, Is.Empty);
    }

    // Nobody knows here whether it has arrived until the studio is back.
    [AvaloniaTest]
    public async Task A_message_without_an_answer_waits_unless_it_has_arrived([Values] bool hasArrived)
    {
        await OpenAsync(TimeSpan.FromSeconds(1));
        Studio.Hold = method => method == RemoteThreadWriteMethods.Send ? Task.Delay(Timeout.Infinite) : Task.CompletedTask;
        Agents.Prompt = "Make a title";
        _ = Agents.SendAsync();
        await SyncedWindow.UntilAsync(() => Agents.IsRunning && Agents.SelectedThreadId is not null, "Nothing is sent.");
        Guid thread = Agents.SelectedThreadId!.Value;
        await LeaveAndComeBackAsync(waiting: 1, () =>
        {
            Studio.Hold = null;
            AgentQueuedMessage message = Agents.QueuedMessages.Single();
            if (hasArrived) Operated.Begin(thread, message.SentAs!.Value, message.Text);
        });

        if (!hasArrived)
        {
            Assert.That(WaitingTexts, Is.EqualTo(new[] { "Make a title" }));
            Assert.That(ReadTexts(), Is.Empty);
            _ = Agents.PromoteQueuedMessageAsync(Agents.QueuedMessages[0]);
            await UntilSentAsync(1);
        }

        Operated.Finish(thread, "There is one.");
        await UntilTextsAsync("> Make a title", "There is one.");
        await SyncedWindow.UntilAsync(() => !Agents.IsRunning, "The turn does not end.");
        Assert.That(WaitingTexts, Is.Empty);
        Assert.That(SentTexts, Has.Length.EqualTo(hasArrived ? 0 : 1));
    }

    [AvaloniaTest]
    public async Task Its_user_can_end_it()
    {
        await OpenAsync();
        Operated.End();
        await SyncedWindow.UntilAsync(() => Shown!.State.Value == OtherProjectState.Ended, "Nothing tells that it was ended.");
        Assert.Multiple(() =>
        {
            Assert.That(Shown!.Notice.Value!.Text, Is.EqualTo(string.Format(SyncStrings.Ended, StudioName)));
            Assert.That(Operated.OpenCount, Is.Zero, "It does not open again by itself.");
        });

        Shown!.Notice.Value!.Action!();
        await UntilOpenAsync();
        await SyncedWindow.UntilAsync(() => Shown!.Notice.Value!.Text == SyncStrings.ViewOnly, "It is not open again.");
        Assert.That(Operated.OpenCount, Is.EqualTo(1));
    }

    // The one before shows meanwhile.
    [AvaloniaTest]
    public async Task A_picture_that_could_not_be_had_comes_once_the_project_is_open_again()
    {
        RecentProjectItem item = await ListAsync();
        void SetPicture(string version, int width)
        {
            Studio.Listed[0] = (Studio.Listed[0].Project with { ThumbnailVersion = version }, CreatePicture(width));
            Studio.Tell();
        }

        SetPicture("1", 16);
        SyncedWindow.List.Open(item);
        await UntilOpenAsync();
        await SyncedWindow.UntilAsync(() => Shown!.Picture.Value?.PixelSize.Width == 16, "The picture does not show.");
        int refused = 0;
        Studio.Hold = method =>
        {
            if (method != RemoteProjectMethods.Thumbnail) return Task.CompletedTask;

            Interlocked.Increment(ref refused);
            throw new RemoteRpcException(RemoteErrorCodes.InternalError, "Not now.");
        };
        SetPicture("2", 32);
        // The list asks for it as well.
        await SyncedWindow.UntilAsync(() => Volatile.Read(ref refused) >= 2, "Nobody asks for the new picture.");

        Studio.Hold = null;
        Operated.End();
        await SyncedWindow.UntilAsync(() => Shown!.State.Value == OtherProjectState.Ended, "Nothing tells that it was ended.");
        Assert.That(Shown!.Picture.Value?.PixelSize.Width, Is.EqualTo(16));
        Shown.Notice.Value!.Action!();

        await SyncedWindow.UntilAsync(() => Shown!.Picture.Value?.PixelSize.Width == 32, "The new picture does not come.");
    }

    private static byte[] CreatePicture(int width)
    {
        using var surface = SkiaSharp.SKSurface.Create(new SkiaSharp.SKImageInfo(width, 9));
        surface.Canvas.Clear(SkiaSharp.SKColors.Red);
        using SkiaSharp.SKImage image = surface.Snapshot();
        using SkiaSharp.SKData data = image.Encode(SkiaSharp.SKEncodedImageFormat.Jpeg, 90);
        return data.ToArray();
    }

    // From the bar above the picture.
    [AvaloniaTest]
    public async Task It_can_be_edited_here()
    {
        await ListAsync();
        string there = await Studio.CreateProjectAsync("Trip", SyncedFolder.CreateText("Summer"));
        RemoteProject project = Studio.Listed[0].Project with { Id = ProjectReader.ReadId(there)!.Value.ToString(), Path = there };
        Studio.Listed[0] = (project, []);
        Operated.Set(project, () => project, Timeline(project.Id));
        Studio.Tell("id-trip");
        await SyncedWindow.UntilAsync(() => SyncedWindow.List.Rows.OfType<RecentProjectItem>().Any(item => item.Project?.Id == project.Id), "The project is not listed.");
        SyncedWindow.List.Open(SyncedWindow.GetItem(Trip, isElsewhere: true));
        await UntilOpenAsync();

        Button button = _window.Window.GetVisualDescendants().OfType<OtherProjectPreview>().Single().FindControl<Button>("NoticeButton")!;
        Assert.That(button.Content, Is.EqualTo(SyncStrings.EditHere));
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await SyncedWindow.UntilAsync(() => TestShell.Project.Sessions.ActiveSession.Value is not null, "The copy does not open.");
        await SyncedWindow.UntilAsync(() => Operated.OpenCount == 0, "The studio still has the project open for this computer.");
        Assert.Multiple(() =>
        {
            Assert.That(Shown, Is.Null);
            Assert.That(_window.Laptop.Sync.Find(TestShell.Project.Sessions.ActiveSession.Value!.FilePath), Is.Not.Null, "It is kept the same with the one over there.");
        });
    }

    [AvaloniaTest]
    public async Task The_row_tells_what_the_agents_do()
    {
        RecentProjectItem item = await ListAsync();
        foreach ((RemoteAgentState state, string? text) in new[]
                 {
                     (RemoteAgentState.Working, SyncStrings.Agent_Working), (RemoteAgentState.NeedsApproval, SyncStrings.Agent_Waiting), (RemoteAgentState.Idle, null),
                 })
        {
            Studio.Listed[0] = (Studio.Listed[0].Project with { AgentState = state }, []);
            Studio.Tell();
            await SyncedWindow.UntilAsync(() => item.Sync.Value?.Text == text, $"The row does not say {text}.");
        }
    }
}
