using System.Runtime.CompilerServices;
using Avalonia.Headless.NUnit;
using Beutl.AgentHost;
using Beutl.Editor;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Html;
using Beutl.Editor.Observers;
using Beutl.Editor.Operations;
using Beutl.Graphics.Shapes;
using Beutl.ProjectSystem;
using Beutl.ViewModels;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class AgentTurnHistoryTrackerTests
{
    [AvaloniaTest]
    public void RevertsContiguousAgentCommitsAndPreservesAnEarlierPendingUserEdit()
    {
        using var history = new HistoryManager(new OperationSequenceGenerator());
        var tracker = new AgentTurnHistoryTracker();
        var turn = tracker.TryBegin(Guid.NewGuid(), Guid.NewGuid(), history)!;
        int value = 0;
        Record(history, () => value, next => value = next, 1);
        turn.TrackEdit(history, () => history.ExecuteInTransaction(() => Record(history, () => value, next => value = next, 2), "Move title"));
        turn.TrackEdit(history, () => history.ExecuteInTransaction(() => Record(history, () => value, next => value = next, 3), "Shorten fade"));

        Assert.That(tracker.Finish(turn).Single().Count, Is.EqualTo(2));
        Assert.That(turn.Changes, Is.EqualTo(new[] { "Move title", "Shorten fade" }));
        Assert.That(tracker.CanRevert(history, turn.Id), Is.True);
        Assert.That(tracker.Revert(history, turn.Id), Is.EqualTo(AgentTurnRevertResult.Reverted));
        Assert.Multiple(() =>
        {
            Assert.That(value, Is.EqualTo(1));
            Assert.That(history.UndoCount, Is.EqualTo(1));
            Assert.That(history.RedoCount, Is.EqualTo(2));
            Assert.That(tracker.CanRevert(history, turn.Id), Is.False);
        });
    }

    [AvaloniaTest]
    public void RejectsARevertIfUserAndAgentCommitsAreInterleaved()
    {
        using var history = new HistoryManager(new OperationSequenceGenerator());
        var tracker = new AgentTurnHistoryTracker();
        var turn = tracker.TryBegin(Guid.NewGuid(), Guid.NewGuid(), history)!;
        int value = 0;
        void SetValue(int next) => Record(history, () => value, result => value = result, next);
        turn.TrackEdit(history, () => history.ExecuteInTransaction(() => SetValue(1)));
        history.ExecuteInTransaction(() => SetValue(2));
        turn.TrackEdit(history, () => history.ExecuteInTransaction(() => SetValue(3)));

        Assert.That(tracker.Finish(turn).Single().Count, Is.EqualTo(2));
        Assert.That(tracker.CanRevert(history, turn.Id), Is.False);
        Assert.That(tracker.Revert(history, turn.Id), Is.EqualTo(AgentTurnRevertResult.HistoryChanged));
        Assert.That(value, Is.EqualTo(3));
        Assert.That(history.UndoCount, Is.EqualTo(3));
    }

    [AvaloniaTest]
    public void RechecksTheUndoStackAfterFlushingADebouncedUserEdit()
    {
        using var history = new HistoryManager(new OperationSequenceGenerator());
        var tracker = new AgentTurnHistoryTracker();
        var turn = tracker.TryBegin(Guid.NewGuid(), Guid.NewGuid(), history)!;
        int value = 0;
        turn.TrackEdit(history, () => history.ExecuteInTransaction(() => Record(history, () => value, next => value = next, 1)));
        tracker.Finish(turn);
        Assert.That(tracker.CanRevert(history, turn.Id), Is.True);

        using var flush = history.BeforeMutation.Subscribe(_ =>
        {
            Record(history, () => value, next => value = next, 2);
            history.Commit("User edit");
        });
        Assert.That(tracker.Revert(history, turn.Id), Is.EqualTo(AgentTurnRevertResult.HistoryChanged));
        Assert.That(value, Is.EqualTo(2));
        Assert.That(history.UndoCount, Is.EqualTo(2));
    }

    [AvaloniaTest]
    public async Task ARequestOnlyTracksItsThreadButEveryHistoryItEdits()
    {
        using var history = new HistoryManager(new OperationSequenceGenerator());
        using var other = new HistoryManager(new OperationSequenceGenerator());
        var tracker = new AgentTurnHistoryTracker();
        var turn = tracker.TryBegin(Guid.NewGuid(), Guid.NewGuid(), history)!;
        int value = 0;
        await tracker.RunRequestAsync(Guid.NewGuid(), () =>
        {
            Assert.That(AgentTurnHistoryTracker.RequestTurn, Is.Null);
            return Task.CompletedTask;
        });
        await tracker.RunRequestAsync(turn.ThreadId, async () =>
        {
            await Task.Yield();
            var routed = AgentTurnHistoryTracker.RequestTurn;
            Assert.That(routed, Is.SameAs(turn));
            routed!.TrackEdit(other, () => other.ExecuteInTransaction(() => Record(other, () => value, next => value = next, 1)), Named("End card"));
        });
        Assert.That(AgentTurnHistoryTracker.RequestTurn, Is.Null);
        Assert.That(tracker.Finish(turn), Is.EqualTo(new[] { (other, "End card", 1) }));
        Assert.That(tracker.HistoriesToRevert(turn.Id), Is.EqualTo(new[] { (other, "End card") }));
        Assert.That(tracker.Revert(history, turn.Id), Is.EqualTo(AgentTurnRevertResult.Unavailable));
        Assert.That(tracker.Revert(other, turn.Id), Is.EqualTo(AgentTurnRevertResult.Reverted));
        Assert.That(value, Is.Zero);
        Assert.That(tracker.HistoriesToRevert(turn.Id), Is.Empty);
    }

    [AvaloniaTest]
    public void RevertsEachHistoryOnItsOwnWhenTheUserEditedOneOfThem()
    {
        using var opening = new HistoryManager(new OperationSequenceGenerator());
        using var endCard = new HistoryManager(new OperationSequenceGenerator());
        var tracker = new AgentTurnHistoryTracker();
        var turn = tracker.TryBegin(Guid.NewGuid(), Guid.NewGuid(), opening)!;
        int first = 0;
        int second = 0;
        turn.TrackEdit(opening, () => opening.ExecuteInTransaction(() => Record(opening, () => first, next => first = next, 1), "Move title"), Named("Opening"));
        turn.TrackEdit(endCard, () => endCard.ExecuteInTransaction(() => Record(endCard, () => second, next => second = next, 1), "Fade out"), Named("End card"));
        turn.TrackEdit(opening, () => opening.ExecuteInTransaction(() => Record(opening, () => first, next => first = next, 2), "Shorten fade"), Named("Opening"));
        Assert.That(tracker.Finish(turn), Is.EqualTo(new[] { (opening, "Opening", 2), (endCard, "End card", 1) }));
        Assert.That(turn.Changes, Is.EqualTo(new[] { "Move title", "Fade out", "Shorten fade" }));

        endCard.ExecuteInTransaction(() => Record(endCard, () => second, next => second = next, 2));
        Assert.That(tracker.CanRevert(opening, turn.Id), Is.True);
        Assert.That(tracker.CanRevert(endCard, turn.Id), Is.False);
        Assert.That(tracker.Revert(opening, turn.Id), Is.EqualTo(AgentTurnRevertResult.Reverted));
        Assert.That(tracker.Revert(endCard, turn.Id), Is.EqualTo(AgentTurnRevertResult.HistoryChanged));
        Assert.Multiple(() =>
        {
            Assert.That(first, Is.Zero);
            Assert.That(second, Is.EqualTo(2));
            Assert.That(tracker.HistoriesToRevert(turn.Id), Is.EqualTo(new[] { (endCard, "End card") }));
        });
    }

    [AvaloniaTest]
    public void KeepsTheSceneOfAHistoryCollectedAfterItsEditorClosedAndReportsItsChanges()
    {
        using var opening = new HistoryManager(new OperationSequenceGenerator());
        var tracker = new AgentTurnHistoryTracker();
        int changes = 0;
        tracker.HistoryChanged += (_, _) => changes++;
        Guid turnId = FinishATurnThatAlsoEditedAClosedScene(tracker, opening, out var endCard);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.That(endCard.TryGetTarget(out _), Is.False);
        Assert.That(tracker.HistoriesToRevert(turnId), Is.EqualTo(new (HistoryManager?, string)[] { (opening, "Opening"), (null, "End card") }));
        changes = 0;
        Assert.That(tracker.Revert(opening, turnId), Is.EqualTo(AgentTurnRevertResult.Reverted));
        Assert.Multiple(() =>
        {
            Assert.That(changes, Is.Positive);
            Assert.That(tracker.HistoriesToRevert(turnId), Is.EqualTo(new (HistoryManager?, string)[] { (null, "End card") }));
        });
    }

    [AvaloniaTest]
    public async Task ATurnRecordsHistoryMutationsAndFollowsTheAgentsOwnUndo()
    {
        try
        {
            (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("agent-turn-history-mutations");
            var binding = new EditViewModelLiveBinding(editor);
            HistoryManager history = editor.HistoryManager;
            var tracker = new AgentTurnHistoryTracker();
            var turn = tracker.TryBegin(Guid.NewGuid(), Guid.NewGuid(), history)!;
            int value = 0;
            void Edit(int next, string name) => history.ExecuteInTransaction(() => Record(history, () => value, set => value = set, next), name);

            await tracker.RunRequestAsync(turn.ThreadId, async () =>
            {
                // A timeline tool commits through the history mutation path, not through InvokeEdit.
                await binding.ExecuteHistoryMutationAsync(static _ => false, _ =>
                {
                    Edit(1, "Split clip");
                    return true;
                });
                binding.InvokeEdit(() => Edit(2, "Recolor"), TimeSpan.FromSeconds(5), CancellationToken.None);
                await binding.ExecuteHistoryMutationAsync(static _ => false, manager => manager.Undo());
                binding.InvokeEdit(() => Edit(3, "Recolor again"), TimeSpan.FromSeconds(5), CancellationToken.None);
            });

            Assert.That(tracker.Finish(turn).Single(), Is.EqualTo((history, editor.Scene.Name.Value, 2)));
            Assert.That(turn.Changes, Is.EqualTo(new[] { "Split clip", "Recolor again" }));
            Assert.That(tracker.Revert(history, turn.Id), Is.EqualTo(AgentTurnRevertResult.Reverted));
            Assert.That(value, Is.Zero);
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public void AReloadThatMovesThePageDoesNotAttributeThePersonsMoveToTheAgentTurn([Values] bool movesPage)
    {
        string folder = Directory.CreateTempSubdirectory("agent-turn-html-").FullName;
        try
        {
            string file = Path.Combine(folder, "film.html");
            File.WriteAllText(file, """
                <div data-composition-id="main" data-duration="20" data-width="640" data-height="360">
                  <section id="next" class="clip" data-start="5" data-duration="2" data-track-index="2">next</section>
                  <section id="title" class="clip" data-start="1" data-duration="2" data-track-index="1">title</section>
                </div>
                """);
            var scene = new Scene(1920, 1080, "s") { Uri = new Uri(Path.Combine(folder, "s.scene")) };
            var sequence = new OperationSequenceGenerator();
            using var history = new HistoryManager(sequence);
            using var observer = new CoreObjectOperationObserver(null, scene, sequence);
            history.Subscribe(observer);
            var host = new HtmlHost(folder, history);
            HtmlCompositionImport import = HtmlCompositionImporter.Prepare(file);
            HtmlCompositionImporter.Add(scene, import, host.GetElementUri, autoAdjustDuration: true);
            using var sync = new HtmlCompositionSync(scene, host)
            {
                Watches = false,
                WriteDelay = TimeSpan.FromHours(1),
                ReadDelay = TimeSpan.FromHours(1),
            };
            sync.Start();
            Element At(string name) => scene.Children.Single(e => e.Name.Value == name);
            static Element Add(Scene scene, string folder, string name, double start, double length, int layer)
            {
                var element = new Element
                {
                    Name = { Value = name },
                    Start = { Value = MediaTime.FromSeconds(start) },
                    Length = { Value = MediaTime.FromSeconds(length) },
                    ZIndex = { Value = layer },
                    Uri = new Uri(Path.Combine(folder, name + ".belm"))
                };
                element.Objects.Add(new EllipseShape());
                scene.AddChild(element, ElementOverlapHandling.Allow, autoAdjustDuration: false);
                return element;
            }

            At("film").ZIndex.Value = 3;
            At("title").ZIndex.Value = 1;
            At("next").ZIndex.Value = 2;
            Add(scene, folder, "base", 0, 20, 0);
            Add(scene, folder, "late", 8, 1, 1);
            Element mine = Add(scene, folder, "mine", 15, 1, 8);
            sync.Flush();
            history.Commit("Set up the composition");
            var tracker = new AgentTurnHistoryTracker();
            var turn = tracker.TryBegin(Guid.NewGuid(), Guid.NewGuid(), history)!;
            turn.TrackEdit(history, () =>
            {
                File.WriteAllText(file, File.ReadAllText(file).Replace(
                    "id=\"title\" class=\"clip\" data-start=\"1\"",
                    $"id=\"title\" class=\"clip\" data-start=\"{(movesPage ? 7 : 3)}\""));
                sync.Reconcile(file);
                mine.ZIndex.Value = 9;
                history.Commit("Move my element");
            }, scene);
            tracker.Finish(turn);
            AgentTurnSceneCapture capture = turn.CaptureScenes().Single();
            var turnScene = new AgentTurnScene(capture);
            string[] changed = [.. turnScene.Changes.Elements.Select(element => element.Name)];
            Assert.Multiple(() =>
            {
                Assert.That(At("film").ZIndex.Value, Is.EqualTo(movesPage ? 4 : 3));
                Assert.That(mine.ZIndex.Value, Is.EqualTo(9));
                Assert.That(changed, Does.Not.Contain("mine"));
                Assert.That(changed, Does.Contain("title"));
            });
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // A file that changes while two turns run can be either one's, and one that changes in another project is neither's. A scene that is edited alone has
    // no project, and its threads go by its own file (#6525).
    [AvaloniaTest]
    public void AFileThatChangesIsTheEditOfTheOnlyTurnOfItsProject([Values] bool isAlone)
    {
        string folder = Path.GetTempPath();
        var scene = new Scene(640, 360, "s") { Uri = new Uri(Path.Combine(folder, "s.scene")) };
        if (!isAlone)
        {
            var project = new Project { Uri = new Uri(Path.Combine(folder, "p.bep")) };
            project.Items.Add(scene);
        }

        string file = Path.Combine(folder, isAlone ? "s.scene" : "p.bep");
        using var history = new HistoryManager(new OperationSequenceGenerator());
        var tracker = new AgentTurnHistoryTracker();
        tracker.TryBegin(Guid.NewGuid(), Guid.NewGuid(), null, Path.Combine(folder, "other.bep"));
        var turn = tracker.TryBegin(Guid.NewGuid(), Guid.NewGuid(), history, file)!;
        void Change() => tracker.ReadFileChange(
            history, scene, () => history.ExecuteInTransaction(() => history.Record(static () => { }, static () => { }), "Read"));

        Change();
        var second = tracker.TryBegin(Guid.NewGuid(), Guid.NewGuid(), history, file)!;
        Change();

        Assert.That(history.GetUndoTransactionsSnapshot().Select(edit => edit.Origin.TurnId).ToArray(), Is.EqualTo(new Guid?[] { turn.Id, null }));
        Assert.That((tracker.Finish(turn).Count, tracker.Finish(second).Count), Is.EqualTo((1, 0)));
    }

    private sealed class HtmlHost(string folder, HistoryManager history) : IHtmlCompositionHost
    {
        public bool AutoAdjustDuration => true;
        public void Invoke(Action action) => action();
        public void InvokeEdit(Action action) => action();
        public void Edit(Action action, string name) => history.ExecuteInTransaction(action, name);
        public void Record(Action apply, Action revert) => history.Record(
            new CustomOperation(apply, revert) { RetainsNoValues = true, SequenceNumber = history.GetNextSequenceNumber() });
        public Uri GetElementUri(Element element) => new(Path.Combine(folder, element.Id.Value.ToString("N") + ".belm"));
        public double? GetMediaLength(string path) => null;
        public void Report(HtmlCompositionReport report) { }
    }

    // Its own frame keeps the end card's history off the test's stack, so the collector can take it once it is closed.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Guid FinishATurnThatAlsoEditedAClosedScene(
        AgentTurnHistoryTracker tracker, HistoryManager opening, out WeakReference<HistoryManager> closed)
    {
        var endCard = new HistoryManager(new OperationSequenceGenerator());
        var turn = tracker.TryBegin(Guid.NewGuid(), Guid.NewGuid(), opening)!;
        EditOnce(turn, opening, "Opening");
        EditOnce(turn, endCard, "End card");
        tracker.Finish(turn);
        endCard.Dispose();
        closed = new WeakReference<HistoryManager>(endCard);
        return turn.Id;
    }

    private static void EditOnce(AgentTurnHistoryTracker.Turn turn, HistoryManager history, string scene)
    {
        int value = 0;
        turn.TrackEdit(history, () => history.ExecuteInTransaction(() => Record(history, () => value, next => value = next, 1)), Named(scene));
    }

    private static Scene Named(string name) => new(640, 360, name);

    private static void Record(HistoryManager history, Func<int> get, Action<int> set, int value)
    {
        int before = get();
        set(value);
        history.Record(() => set(value), () => set(before));
    }
}
