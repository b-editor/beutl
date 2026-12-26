using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Agents;
using Beutl.Controls;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

// How a thread that fills the agent tab moves, frame by frame, seen from its end.
[TestFixture]
public sealed class AgentTabMotionTests
{
    private sealed class Stage : IAsyncDisposable
    {
        private readonly ThemeVariantScope _theme = ThemeVariantScope.Use(ThemeVariant.Dark);
        private readonly AgentTabTestWorkspace _workspace = new();
        private readonly TaskCompletionSource _end = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly AgentTabView _view;
        private AgentTurnRequest? _request;
        private FrameClock? _clock;

        public Stage()
        {
            Model = _workspace.CreateWorkspace(_workspace.Editor);
            _view = new AgentTabView { DataContext = Model };
            Window = AgentTabViewTests.CreateDockWindow(_view, ThemeVariant.Dark, 520, 640);
        }

        public AgentTabViewModel Model { get; }

        public Window Window { get; }

        public FrameClock Clock => _clock!;

        public ScrollViewer Scroll => Find<ScrollViewer>("TimelineScroll");

        public double EndOffset => Scroll.Extent.Height - Scroll.Viewport.Height;

        public AgentMarkdownRenderer LastReply => Replies.Last();

        public Control Status =>
            All<RollingContent>().Single(content => content.FindAncestorOfType<AgentTimelineView>() is not null);

        // Where the thread ends, right above the room the composer takes.
        public Control End => Find<Border>("TimelineBottomInset");

        private IEnumerable<AgentMarkdownRenderer> Replies =>
            All<AgentMarkdownRenderer>().Where(text => text.DataContext is AgentAssistantItem);

        // Fills a thread, and leaves the agent to the test after that.
        public async Task StartAsync()
        {
            await Model.InitializeAsync();
            Window.Show();
            await FillThreadAsync(5);
            _clock = new FrameClock(Window);
            Play();
            Assert.That(EndOffset, Is.GreaterThan(100), "The thread does not fill the tab.");
            Assert.That(Scroll.Offset.Y, Is.EqualTo(EndOffset).Within(0.5), "The thread is not at its end.");
        }

        public async Task FillThreadAsync(int turns)
        {
            _workspace.Bridge.Script = (request, _) =>
            {
                _request = request;
                StartTool("read");
                EndTool("read");
                StartTool("edit");
                EndTool("edit");
                Say("The step is done, and the title stays within the safe area.");
                return Task.CompletedTask;
            };
            for (int i = 0; i < turns; i++)
            {
                Model.Prompt = $"Tidy step {i} of the intro.";
                await Model.SendAsync();
                await UntilAsync(() => !Model.IsRunning);
            }

            await UntilDrawnAsync();
            _workspace.Bridge.Script = (request, ct) =>
            {
                _request = request;
                return _end.Task.WaitAsync(ct);
            };
        }

        // Draws frames until everything has arrived.
        public void Play(Action? look = null)
        {
            for (TimeSpan at = TimeSpan.Zero; at < TimeSpan.FromMilliseconds(500); at += FrameClock.Frame)
            {
                Clock.NextFrame();
                look?.Invoke();
            }
        }

        // Where the control is in the window now and in each frame until everything has arrived.
        public double[] Watch(Control control, Action? look = null)
        {
            List<double> places = [Top(control)];
            Play(() =>
            {
                places.Add(Top(control));
                look?.Invoke();
            });
            return [.. places];
        }

        public double Top(Control control) => control.TranslatePoint(default, Window)!.Value.Y;

        // Sends what the composer holds, and returns once the agent has its turn.
        public Task SendAsync()
        {
            _request = null;
            _ = Model.SendAsync();
            return UntilAsync(() =>
                _request is not null
                && Model.DisplayTimeline.OfType<AgentTurnWorkItem>().Any(turn => turn.Header.IsRunning)
            );
        }

        public Task EndTurnAsync()
        {
            _end.SetResult();
            return UntilAsync(() => !Model.IsRunning);
        }

        // Says something and ends the turn before the timeline has shown it.
        public async Task EndTurnAsync(string reply)
        {
            Say(reply);
            await EndTurnAsync();
            await UntilDrawnAsync();
        }

        public Task StartToolAsync(string id)
        {
            StartTool(id);
            return UntilAsync(() =>
                Model.Timeline.OfType<AgentToolItem>().Any(tool => tool.ToolCallId == id + _request!.TurnId)
            );
        }

        public Task EndToolAsync(string id)
        {
            EndTool(id);
            return UntilAsync(() =>
                Model
                    .Timeline.OfType<AgentToolItem>()
                    .Concat(Model.Timeline.OfType<AgentToolGroupItem>().SelectMany(group => group.Tools))
                    .Single(tool => tool.ToolCallId == id + _request!.TurnId)
                    .IsSuccessful
            );
        }

        public async Task SayAsync(string text)
        {
            Say(text);
            await UntilAsync(() => Model.Timeline.OfType<AgentAssistantItem>().Any(reply => reply.Text == text));
            await UntilDrawnAsync();
        }

        // Asks whether a tool may run. The task ends once the answer has reached the agent.
        public async Task<Task> AskAsync(string tool)
        {
            Task asked = _workspace.Bridge.AskPermissionAsync(_request!, tool, null, CancellationToken.None);
            await UntilAsync(() => Model.HasActivePermission);
            return asked;
        }

        private void StartTool(string id) =>
            _workspace.Bridge.Emit(
                new AgentToolCallStarted(
                    _request!.ThreadId,
                    _request.TurnId,
                    DateTimeOffset.UtcNow,
                    id + _request.TurnId,
                    id
                )
            );

        private void EndTool(string id) =>
            _workspace.Bridge.Emit(
                new AgentToolCallCompleted(
                    _request!.ThreadId,
                    _request.TurnId,
                    DateTimeOffset.UtcNow,
                    id + _request.TurnId,
                    AgentToolStatus.Completed,
                    [new AgentToolOutput("text", "Done")]
                )
            );

        private void Say(string text) =>
            _workspace.Bridge.Emit(
                new AgentAssistantMessageCompleted(
                    _request!.ThreadId,
                    _request.TurnId,
                    DateTimeOffset.UtcNow,
                    text,
                    "reply" + _request.TurnId
                )
            );

        // LiveMarkdown reads a reply on another thread.
        public Task UntilDrawnAsync() =>
            UntilAsync(() =>
            {
                AgentMarkdownRenderer[] replies = [.. Replies];
                return replies.Length
                        == Model.DisplayTimeline.OfType<AgentAssistantItem>().Count()
                            + Model
                                .DisplayTimeline.OfType<AgentTurnWorkItem>()
                                .Where(turn => turn.IsExpanded)
                                .Sum(turn => turn.Entries.OfType<AgentAssistantItem>().Count())
                    && replies.All(reply => reply.DocumentUpdate is not null);
            });

        public T Find<T>(string name, bool last = false)
            where T : Control
        {
            IEnumerable<T> found = All<T>().Where(control => control.Name == name);
            return last ? found.Last() : found.Single();
        }

        public IEnumerable<T> All<T>()
            where T : Control =>
            _view.GetVisualDescendants().OfType<T>().Where(control => control.IsEffectivelyVisible);

        private Task UntilAsync(Func<bool> condition) => HeadlessTestHelpers.WaitUntilAsync(condition);

        public async ValueTask DisposeAsync()
        {
            _clock?.Dispose();
            _end.TrySetResult();
            Window.Close();
            HeadlessTestHelpers.Settle();
            Model.Dispose();
            await _workspace.DisposeAsync();
            _theme.Dispose();
        }
    }

    [AvaloniaTest]
    public async Task A_message_goes_up_into_the_thread_without_a_jump()
    {
        await using var stage = new Stage();
        await stage.StartAsync();
        Control reply = stage.LastReply;
        stage.Model.Prompt = "Now fade the title in.\nKeep the music.\nThen check the cut.";
        stage.Play();

        double before = stage.Top(reply);
        await stage.SendAsync();
        double[] places = stage.Watch(reply);
        Assert.That(before - places[^1], Is.GreaterThan(60));
        HeightMotionTests.AssertGlides(places, before, places[^1]);
        Assert.That(stage.Scroll.Offset.Y, Is.EqualTo(stage.EndOffset).Within(0.5));
    }

    // What the agent does comes in at the end of the thread, which stays where it is, and pushes the rest up, and what folds
    // there lets it down again. A tool that runs says so in its own row, which takes the place of the status as it comes in, and
    // the status comes back below it when it ends.
    [AvaloniaTest]
    public async Task The_end_of_the_thread_stays_in_place_as_the_agent_works()
    {
        await using var stage = new Stage();
        await stage.StartAsync();
        Control reply = stage.LastReply;
        stage.Model.Prompt = "Check the cut.";
        await stage.SendAsync();
        stage.Play();
        Control end = stage.End;
        double place = stage.Top(end);

        await stage.StartToolAsync("read");
        double[] still = stage.Watch(reply, KeepsTheEnd);
        Assert.That(
            still.Max() - still.Min(),
            Is.LessThanOrEqualTo(1),
            "The first tool did not take the place of the status."
        );
        await stage.EndToolAsync("read");
        Assert.That(Watch(), Is.Negative, "The status did not come back below the tool.");
        await stage.StartToolAsync("edit");
        Assert.That(Watch(), Is.Negative, "The second tool did not push the thread up.");
        await stage.EndToolAsync("edit");
        Assert.That(
            stage.Model.DisplayTimeline.OfType<AgentTurnWorkItem>().Last().Entries.Single(),
            Is.InstanceOf<AgentToolGroupItem>()
        );
        Assert.That(Watch(), Is.Positive, "The two tools did not fold into one row.");

        // How far the reply above goes.
        double Watch()
        {
            double[] places = stage.Watch(reply, KeepsTheEnd);
            HeightMotionTests.AssertGlides(places, places[0], places[^1]);
            return places[^1] - places[0];
        }

        void KeepsTheEnd() => Assert.That(stage.Top(end), Is.EqualTo(place), "The end of the thread moved.");
    }

    // The reply leaves the rows of its turn as they fold away, and its footer takes the place of the status.
    [AvaloniaTest]
    public async Task The_reply_stays_in_place_as_its_turn_ends()
    {
        await using var stage = new Stage();
        await stage.StartAsync();
        stage.Model.Prompt = "Check the cut.";
        await stage.SendAsync();
        await stage.StartToolAsync("read");
        await stage.EndToolAsync("read");
        await stage.StartToolAsync("edit");
        await stage.EndToolAsync("edit");
        await stage.SayAsync(
            "The cut is clean, the title stays within the safe area, and the music still starts on the first frame."
        );
        stage.Play();

        AgentMarkdownRenderer reply = stage.LastReply;
        Control above = stage.All<AgentMarkdownRenderer>().Reverse().Skip(1).First();
        double place = stage.Top(reply);
        await stage.EndTurnAsync();
        double[] places = stage.Watch(above, () =>
            Assert.That((stage.LastReply, stage.Top(reply)), Is.EqualTo((reply, place)), "The reply moved.")
        );
        Assert.That(places[^1] - places[0], Is.Positive, "The turn did not fold away.");
        HeightMotionTests.AssertGlides(places, places[0], places[^1]);
        Assert.That(stage.Find<RevealHost>("TurnWorkBody", last: true).Child, Is.Null);
    }

    // Some providers send the whole reply and end the turn with it. It goes over to the list below the turn before it shows.
    [AvaloniaTest]
    public async Task A_reply_that_comes_with_the_end_of_its_turn_glides_in()
    {
        await using var stage = new Stage();
        await stage.StartAsync();
        stage.Model.Prompt = "Check the cut.";
        await stage.SendAsync();
        await stage.StartToolAsync("read");
        stage.Play();

        Control above = stage.LastReply;
        double before = stage.Top(above);
        await stage.EndTurnAsync(
            "The cut is clean, and the title stays within the safe area.\n\nThe music still starts on the first frame."
        );
        double[] places = stage.Watch(above);
        Assert.That(Math.Abs(places[^1] - before), Is.GreaterThan(10));
        HeightMotionTests.AssertGlides(places, before, places[^1]);
        Assert.That(stage.LastReply, Is.Not.SameAs(above));
        AgentRow row = stage.LastReply.FindAncestorOfType<AgentRow>()!;
        Assert.That(
            (row.Opacity, row.IsHitTestVisible),
            Is.EqualTo((1d, true)),
            "The reply is not there, or cannot be clicked."
        );
    }

    // The rows of one thread do not turn into those of another.
    [AvaloniaTest]
    public async Task Another_thread_is_in_place_at_once_and_fades_in()
    {
        await using var stage = new Stage();
        await stage.StartAsync();
        AgentThreadMetadata first = stage.Model.SelectedThread!;
        await stage.Model.NewThreadAsync();
        await stage.FillThreadAsync(2);
        stage.Play();

        await stage.Model.SelectThreadAsync(first);
        await stage.UntilDrawnAsync();
        Control rows = stage.Find<StackPanel>("TimelineContentColumn");
        stage.Clock.NextFrame();
        double opacity = rows.Opacity;
        Control reply = stage.LastReply;
        Assert.That(stage.Watch(reply).Distinct().Count(), Is.EqualTo(1), "The rows moved into place.");
        Assert.That((opacity < 1, rows.Opacity), Is.EqualTo((true, 1d)));
    }

    // Another name for a thread takes the place of the one before, and what stands beside it goes along. The name of another
    // thread is there at once.
    [AvaloniaTest]
    public async Task The_name_of_a_thread_gives_way_to_another_one()
    {
        await using var stage = new Stage();
        await stage.StartAsync();
        AgentThreadMetadata thread = stage.Model.SelectedThread!;
        Button button = stage.Find<Button>("ThreadSwitcherButton");
        RollingContent title = stage
            .All<RollingContent>()
            .Single(content => content.FindAncestorOfType<AgentThreadBar>() is not null);
        double before = button.Bounds.Width;
        await stage.Model.RenameThreadAsync(thread, "Intro");
        Assert.That(title.Children, Has.Count.EqualTo(2));
        List<double> widths = [before];
        stage.Play(() => widths.Add(button.Bounds.Width));
        double[] onTheWay = [.. widths.Distinct().Skip(1).SkipLast(1)];
        Assert.Multiple(() =>
        {
            Assert.That(title.Children, Has.Count.EqualTo(1));
            Assert.That(before - widths[^1], Is.GreaterThan(20), "The names are of the same width.");
            Assert.That(widths, Is.Ordered.Descending);
            Assert.That(onTheWay, Has.Length.GreaterThan(3), string.Join(' ', widths));
        });

        await stage.Model.NewThreadAsync();
        Assert.That(title.Children, Has.Count.EqualTo(1));
        await stage.Model.SelectThreadAsync(thread);
        Assert.That(title.Children, Has.Count.EqualTo(1));

        // Another thread has its name at its own width at once, even while a name is on its way.
        await stage.Model.RenameThreadAsync(thread, "The opener of the coffee shop");
        stage.Clock.Advance(FrameClock.Frame * 3);
        await stage.Model.NewThreadAsync();
        stage.Clock.NextFrame();
        double width = button.Bounds.Width;
        stage.Play(() => Assert.That(button.Bounds.Width, Is.EqualTo(width)));
    }

    // The agent goes on while the pane shows another tab. Coming back, the thread keeps the rows it had, as they took time to
    // lay out, and what is new is in place.
    [AvaloniaTest]
    public async Task A_thread_that_went_on_out_of_sight_is_in_place_when_its_tab_comes_back()
    {
        await using var stage = new Stage();
        await stage.StartAsync();
        stage.Model.Prompt = "Check the cut.";
        await stage.SendAsync();
        await stage.StartToolAsync("read");
        stage.Clock.Advance(FrameClock.Frame * 3);
        // The status leaves while the tool says what runs.
        AgentRow[] rows = [.. stage.All<AgentRow>().Where(row => row.DataContext is not AgentLiveStatusItem)];
        Control end = stage.End;

        object? content = stage.Window.Content;
        stage.Window.Content = null;
        stage.Clock.NextFrame();
        await stage.EndToolAsync("read");
        await stage.StartToolAsync("edit");
        stage.Window.Content = content;
        stage.Clock.NextFrame();

        AgentRow[] now = [.. stage.All<AgentRow>()];
        Assert.That(rows.Except(now), Is.Empty, "Rows were built again.");
        Assert.That(
            now.Except(rows).Single().DataContext,
            Is.InstanceOf<AgentToolItem>(),
            "The second tool is not there."
        );
        Assert.That(now.Select(row => row.Opacity), Is.All.EqualTo(1));
        Assert.That(stage.Scroll.Offset.Y, Is.EqualTo(stage.EndOffset).Within(0.5));
        Assert.That(stage.Watch(end).Distinct().Count(), Is.EqualTo(1), "The rows moved into place.");
    }

    // Opened, a turn pushes down what is below it. Closed at the end of the thread, it lets down what is above it.
    [AvaloniaTest]
    public async Task A_turn_opens_under_the_pointer_and_closes_above_its_reply()
    {
        await using var stage = new Stage();
        await stage.StartAsync();
        ToggleButton turn = stage.Find<ToggleButton>("TurnStatsToggle", last: true);
        Control reply = stage.LastReply;

        double place = stage.Top(turn);
        HeadlessTestHelpers.Click(turn, move: true, ticks: 0);
        double[] places = stage.Watch(reply, () =>
            Assert.That(stage.Top(turn), Is.EqualTo(place), "The turn moved away from the pointer.")
        );
        Assert.That(places[^1] - places[0], Is.GreaterThan(20));
        HeightMotionTests.AssertGlides(places, places[0], places[^1]);

        stage.Scroll.Offset = new Vector(0, stage.EndOffset);
        stage.Play();
        place = stage.Top(reply);
        double opened = stage.Top(turn);
        HeadlessTestHelpers.Click(turn, move: true, ticks: 0);
        places = stage.Watch(turn, () => Assert.That(stage.Top(reply), Is.EqualTo(place), "The reply moved."));
        HeightMotionTests.AssertGlides(places, opened, places[^1]);
        Assert.That(places[^1] - opened, Is.GreaterThan(20));
    }

    // The end of the thread stays right above a card that asks something, and above the composer that takes its place again.
    [AvaloniaTest]
    public async Task The_thread_goes_along_as_a_card_takes_the_composers_place()
    {
        await using var stage = new Stage();
        await stage.StartAsync();
        stage.Model.Prompt = "Check the cut.";
        await stage.SendAsync();
        stage.Play();
        Control status = stage.Status;
        Control deck = stage.Find<Grid>("BottomDeck");
        double gap = stage.Top(deck) - stage.Top(status);
        double bottom = stage.Top(deck) + deck.Bounds.Height;
        double composer = stage.Top(deck);

        Task asked = await stage.AskAsync("Write a file");
        double card = Watch(composer);
        Assert.That(composer - card, Is.GreaterThan(20), "The card is not higher than the composer.");

        stage.Model.ActivePermission!.Respond(AgentPermissionDecision.AllowOnce);
        await asked;
        await HeadlessTestHelpers.WaitUntilAsync(() => !stage.Model.HasActivePermission);
        Assert.That(Watch(card), Is.EqualTo(composer).Within(0.5));

        // Where the deck goes to.
        double Watch(double from)
        {
            double[] places = stage.Watch(deck, () =>
                Assert.Multiple(() =>
                {
                    Assert.That(
                        stage.Top(deck) + deck.Bounds.Height,
                        Is.EqualTo(bottom),
                        "The deck left the bottom of the tab."
                    );
                    Assert.That(
                        stage.Top(deck) - stage.Top(status),
                        Is.EqualTo(gap).Within(1),
                        "The end of the thread did not go along."
                    );
                })
            );
            HeightMotionTests.AssertGlides(places, from, places[^1]);
            return places[^1];
        }
    }

    [AvaloniaTest]
    public async Task The_way_back_to_the_end_glides_and_ends_where_the_user_scrolls()
    {
        await using var stage = new Stage();
        await stage.StartAsync();
        ScrollViewer scroll = stage.Scroll;
        double end = stage.EndOffset;
        Click();
        List<double> offsets = [end - 200];
        stage.Play(() => offsets.Add(scroll.Offset.Y));
        HeightMotionTests.AssertGlides(offsets, end - 200, end);
        Assert.That(stage.All<Button>().Any(button => button.Name == "ScrollToBottomButton"), Is.False);

        Click();
        stage.Clock.Advance(FrameClock.Frame * 6);
        Assert.That(scroll.Offset.Y, Is.InRange(end - 190, end - 10));
        scroll.Offset = new Vector(0, end - 150);
        stage.Play();
        Assert.That(scroll.Offset.Y, Is.EqualTo(end - 150), "The way to the end went on against the user.");

        // Whoever sends a message wants to see it.
        stage.Model.Prompt = "Check the cut.";
        await stage.SendAsync();
        stage.Play();
        Assert.That(scroll.Offset.Y, Is.EqualTo(stage.EndOffset).Within(0.5).And.GreaterThan(end));

        void Click()
        {
            scroll.Offset = new Vector(0, end - 200);
            stage.Play();
            HeadlessTestHelpers.Click(stage.Find<Button>("ScrollToBottomButton"), move: true, ticks: 0);
        }
    }
}
