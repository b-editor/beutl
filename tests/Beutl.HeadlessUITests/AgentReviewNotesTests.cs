using System.Reactive.Linq;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Components.Views;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Point = Avalonia.Point;
using Vector = Avalonia.Vector;

namespace Beutl.HeadlessUITests;

// Notes for the agent on the preview and the timeline of a real editor, which wait in the composer and go with the next message.
[TestFixture, NonParallelizable]
public sealed class AgentReviewNotesTests
{
    [Test]
    public void ReviewNotesKeepTheExactFrameAtAnElementBoundary()
    {
        var scene = new Scene();
        using var session = new AgentReviewSession(Mock.Of<IEditorContext>(editor => editor.Object == scene));
        Rational[] rates = [new(30, 1), new(24, 1), new(25, 1), new(50, 1), new(60, 1), new(120, 1),
            new(24000, 1001), new(30000, 1001), new(60000, 1001)];
        foreach (Rational rate in rates)
            foreach (MediaTime offset in new[] { MediaTime.Zero, MediaTime.FromSeconds(1), MediaTime.FromFrames(7, rate), MediaTime.FromSeconds(3600) })
                foreach (int frame in new[] { 10, 0, 1, 2, 11, 29, 30, 59, 60, 100, 1000 })
                {
                    scene.Start.Value = offset;
                    MediaTime start = offset + MediaTime.FromFrames(frame, rate);
                    MediaTime end = offset + MediaTime.FromFrames(frame + 1, rate);
                    var previous = new Element { Start = { Value = start - (end - start) }, Length = { Value = end - start } };
                    var current = new Element { Start = { Value = start }, Length = { Value = end - start } };
                    string context = $"rate={rate}, sceneStart={offset}, frame={frame}";
                    foreach (MediaTime? last in new MediaTime?[] { null, end })
                    {
                        var note = session.Create(start, last);
                        string json = JsonSerializer.Serialize(note, AgentTimelineJson.Options);
                        var saved = JsonSerializer.Deserialize<AgentReviewNote>(json, AgentTimelineJson.Options)!;
                        MediaTime recovered = offset + MediaTime.FromSeconds(saved.StartSeconds);
                        Assert.That(current.Range.Contains(recovered), Is.True, context);
                        Assert.That(previous.Range.Contains(recovered), Is.False, context);
                        Assert.That(recovered, Is.EqualTo(start), context);
                        Assert.That(session.TimeOf(saved, saved.StartSeconds), Is.EqualTo(start), context);
                        if (last.HasValue)
                            Assert.That(session.TimeOf(saved, saved.EndSeconds!.Value), Is.EqualTo(end), context);
                    }
                }
    }

    [AvaloniaTest]
    public async Task MarksOnThePreviewAndTheRulerWaitInTheComposerAndGoAlongWithTheMessage()
    {
        await using var ui = await EditorWindow.OpenAsync("Teaser");
        PlayerView player = ui.Player;
        HeadlessTestHelpers.Click(player.noteToolButton, move: true, ticks: 3);
        Assert.That(ui.Editor.Player.IsNoteMode.Value, Is.True);

        // A click marks the element under it.
        ui.Click(ui.OnFrame(80, 40));
        await WaitForEditorAsync(() => player.NoteFlyout);
        ui.Capture("1-element");
        await WriteAsync(player.NoteFlyout!, "Too close to the edge. Give it more room");
        await HeadlessTestHelpers.WaitUntilAsync(() => ui.Notes.Length == 1);
        await HeadlessTestHelpers.WaitUntilAsync(
            () => ui.Editor.FindToolTab<AgentTabViewModel>() is { IsSelected.Value: true }, message: "The tab does not come into sight.");
        AgentTabViewModel tab = ui.Editor.FindToolTab<AgentTabViewModel>()!;
        Assert.That(player.framePanel.IsFocused, Is.True, "The tab comes into sight without the focus.");

        ui.Drag(ui.OnFrame(400, 150), ui.OnFrame(600, 350));
        await WaitForEditorAsync(() => player.NoteFlyout);
        ui.Capture("2-box");
        await WriteAsync(player.NoteFlyout!, "Make this blue");
        await HeadlessTestHelpers.WaitUntilAsync(() => ui.Notes.Length == 2);

        HeadlessTestHelpers.Click(player.notePenButton, move: true, ticks: 3);
        ui.Drag([.. Enumerable.Range(0, 40).Select(i => ui.OnFrame(320 + 60 * Math.Cos(i * 0.16), 200 + 40 * Math.Sin(i * 0.16)))]);
        await WaitForEditorAsync(() => player.NoteFlyout);
        ui.Capture("3-drawing");
        await WriteAsync(player.NoteFlyout!, "Something should happen here");
        await HeadlessTestHelpers.WaitUntilAsync(() => ui.Notes.Length == 3);

        Point from = ui.OnRuler(200);
        ui.Drag(from, from + new Vector(150, 0));
        await WaitForEditorAsync(() => ui.Timeline.NoteFlyout);
        ui.Capture("4-range");
        await WriteAsync(ui.Timeline.NoteFlyout!, "Speed this up");
        await HeadlessTestHelpers.WaitUntilAsync(() => ui.Notes.Length == 4);
        // The tab takes each note once it is ready for it.
        await HeadlessTestHelpers.WaitUntilAsync(() => tab.Notes.Count == 4 && tab.CanSend);
        SkipMotion(ui);
        ui.Capture("5-composer");
        Assert.Multiple(() =>
        {
            Assert.That(tab.Notes.Select(item => (item.Number, item.Text, item.Detail)), Is.EqualTo(new[]
            {
                (1, "Too close to the edge. Give it more room", "0:02.4 · Title"),
                (2, "Make this blue", "0:02.4 · Sphere"),
                (3, "Something should happen here", "0:02.4 · Backdrop"),
                (4, "Speed this up", "0:00.3–0:01.3")
            }));
            Assert.That(tab.Notes.Select(item => item.Picture?.HasThumbnail), Is.EqualTo(new bool?[] { true, true, true, null }));
            Assert.That(ui.Ruler.NoteRanges.Select(range => (range.Number, (range.End - range.Start).ToSeconds())), Is.EqualTo(new[] { (4, 1.0) }));
            Assert.That(tab.CanSend, Is.True, "The notes are enough for a message.");
        });

        AgentTurnRequest? sent = null;
        ui.Workspace.Bridge.Script = (request, _) =>
        {
            sent = request;
            return Task.CompletedTask;
        };
        await tab.SendAsync();
        HeadlessTestHelpers.Render(30);
        ui.Capture("6-sent");
        AgentReviewNote[] notes = [.. sent!.Notes!];
        string Id(Element element) => element.Id.Value.ToString("D");
        Assert.Multiple(() =>
        {
            Assert.That(notes.Select(note => (note.StartSeconds, note.EndSeconds)),
                Is.EqualTo(new (double, double?)[] { (2.4, null), (2.4, null), (2.4, null),
                    (MediaTime.FromFrames(10, new(30, 1)).ToSeconds(), MediaTime.FromFrames(40, new(30, 1)).ToSeconds()) }), "Times count from the scene's start.");
            Assert.That(notes.Select(note => (note.SceneId, note.SceneName)), Is.All.EqualTo((ui.Scene.Id.Value.ToString("D"), "Teaser")));
            Assert.That(notes.Take(2).Select(note => note.Region), Is.EqualTo(new[] { new AgentNoteRegion(20, 20, 260, 40), new(400, 150, 200, 200) })
                .Using<AgentNoteRegion>((a, b) => Near(a, b)), "A click takes the whole element.");
            Assert.That(notes[2].Region!.Path, Has.Count.EqualTo(80));
            Assert.That(Near(notes[2].Region! with { Path = null }, new(260, 160, 120, 80)), Is.True, notes[2].Region!.ToString());
            Assert.That(notes.Select(note => note.Elements?.Select(element => element.Id)), Is.EqualTo(new string[]?[]
            {
                [Id(ui.Title)], [Id(ui.Sphere), Id(ui.Backdrop)], [Id(ui.Backdrop)], null
            }));
            Assert.That(ui.Notes, Is.Empty);
            Assert.That(player.noteOverlay.ShownNotes, Is.Empty);
            Assert.That(ui.Ruler.NoteRanges, Is.Empty);
        });
        using var picture = Bitmap.FromFile(notes[0].ImagePath!);
        Assert.Multiple(() =>
        {
            Assert.That((picture.Width, picture.Height), Is.EqualTo((640, 360)));
            foreach (var (x, y) in new[] { (150, 20), (150, 60), (20, 40) })
                Assert.That(IsMark(picture, x, y), Is.True, $"The mark goes around the title: {PixelAt(picture, x, y)} at {x}, {y}.");
            Assert.That(IsMark(picture, 460, 240) || IsMark(picture, 150, 40), Is.False);
        });
    }

    [AvaloniaTest]
    public async Task AMarkIsDroppedOrKeptAsTheUserGoesOnAndItsNumberEditsIt()
    {
        await using var ui = await EditorWindow.OpenAsync("Review");
        PlayerView player = ui.Player;
        ui.Editor.Player.SelectPreviewTool(PreviewTool.Note);

        ui.Click(ui.OnFrame(80, 40));
        await WaitForEditorAsync(() => player.NoteFlyout);
        Press(player.NoteFlyout!, "Never mind", PhysicalKey.Escape);
        await HeadlessTestHelpers.WaitUntilAsync(() => player.NoteFlyout is null && Pictures(ui).Length == 0);
        Assert.That((player.noteOverlay.Pending, ui.Notes.Length, ui.Editor.FindToolTab<AgentTabViewModel>()), Is.EqualTo(((AgentNoteRegion?)null, 0, (AgentTabViewModel?)null)));

        // The press that closes the editor keeps what was typed, and makes the next mark.
        ui.Click(ui.OnFrame(80, 40));
        await WaitForEditorAsync(() => player.NoteFlyout);
        TopLevel.GetTopLevel(player.NoteFlyout!.Editor)!.KeyTextInput("Bigger");
        AgentNoteFlyout first = player.NoteFlyout;
        // Enter belongs to the input method while it composes.
        Compose(first.Editor.NoteBox, "変換");
        Press(first, "", PhysicalKey.Enter);
        Assert.That((first.IsOpen, ui.Notes.Length), Is.EqualTo((true, 0)));
        Compose(first.Editor.NoteBox, null);
        ui.Click(ui.OnFrame(490, 240));
        await HeadlessTestHelpers.WaitUntilAsync(() => player.NoteFlyout is { } next && next != first && next.Editor.NoteBox.IsFocused && ui.Notes.Length == 1);
        // Nothing was typed, so going on elsewhere drops the mark.
        ui.Click(ui.OnRuler(400));
        await HeadlessTestHelpers.WaitUntilAsync(() => player.NoteFlyout is null && Pictures(ui).Length == 1);
        Assert.That(ui.Notes.Select(note => note.Text), Is.EqualTo(new[] { "Bigger" }));

        ui.Clock.Seek(ui.Time);
        await ui.RenderPreviewAsync();
        await EditAsync("Bigger", box => Press(box, " and bolder", PhysicalKey.Enter));
        await HeadlessTestHelpers.WaitUntilAsync(() => ui.Notes.Single().Text == "Bigger and bolder");
        await EditAsync("Bigger and bolder", box => HeadlessTestHelpers.Click(box.Editor.RemoveButton, move: true, ticks: 3));
        await HeadlessTestHelpers.WaitUntilAsync(() => ui.Notes.Length == 0 && Pictures(ui).Length == 0);

        async Task EditAsync(string text, Action<AgentNoteFlyout> edit)
        {
            Assert.That(player.noteOverlay.ShownNotes, Has.Count.EqualTo(1));
            AgentNoteFlyout? before = player.NoteFlyout;
            ui.Click(player.noteOverlay.TranslatePoint(player.noteOverlay.GetBadgeBounds(player.noteOverlay.ShownNotes[0].Note)!.Value.Center, ui.Window)!.Value);
            await HeadlessTestHelpers.WaitUntilAsync(() => player.NoteFlyout is { } flyout && flyout != before && flyout.Editor.NoteBox.IsFocused);
            Assert.That(player.NoteFlyout!.Editor.Text, Is.EqualTo(text));
            edit(player.NoteFlyout);
        }
    }

    [AvaloniaTest]
    public async Task TheRulerTakesARangeOnlyWithTheNoteToolAndAClickStillSeeks()
    {
        await using var ui = await EditorWindow.OpenAsync("Ranges");
        ui.Drag(ui.OnRuler(200), ui.OnRuler(350));
        MediaTime scrubbed = ui.Clock.CurrentTime.Value;
        Assert.That((ui.Timeline.NoteFlyout, ui.Ruler.NoteRanges.Count), Is.EqualTo(((AgentNoteFlyout?)null, 0)));

        ui.Editor.Player.SelectPreviewTool(PreviewTool.Note);
        ui.Click(ui.OnRuler(500));
        Assert.That((ui.Timeline.NoteFlyout, ui.Ruler.NoteRanges.Count), Is.EqualTo(((AgentNoteFlyout?)null, 0)));
        Assert.That(ui.Clock.CurrentTime.Value, Is.GreaterThan(scrubbed));

        // Backwards, and past the start of the scene, where the range ends.
        ui.Drag(ui.OnRuler(350), ui.OnRuler(20));
        await WaitForEditorAsync(() => ui.Timeline.NoteFlyout);
        Assert.That(ui.Ruler.NoteRanges.Single().Start, Is.EqualTo(ui.Scene.Start.Value));
        Press(ui.Timeline.NoteFlyout!, "", PhysicalKey.Escape);
        await HeadlessTestHelpers.WaitUntilAsync(() => ui.Ruler.NoteRanges.Count == 0);
        Assert.That(ui.Notes, Is.Empty);

        // Let go over the preview, the drag has still ended.
        ui.Drag(ui.OnRuler(200), ui.OnRuler(350), ui.OnFrame(320, 180));
        await WaitForEditorAsync(() => ui.Timeline.NoteFlyout);
        await WriteAsync(ui.Timeline.NoteFlyout!, "Faster");
        await HeadlessTestHelpers.WaitUntilAsync(() => ui.Notes.Length == 1 && ui.Ruler.NoteRanges.Count == 1);
        // Its times count from the start of the scene, which can move.
        MediaTime from = ui.Ruler.NoteRanges[0].Start, later = MediaTime.FromSeconds(1);
        ui.Scene.Start.Value += later;
        Assert.That(ui.Ruler.NoteRanges[0].Start, Is.EqualTo(from + later));
        ui.Editor.GetRequiredService<AgentReviewSession>().Remove(ui.Notes[0].Id);

        ui.Editor.Player.SelectPreviewTool(PreviewTool.Move);
        ui.Drag(ui.OnRuler(200), ui.OnRuler(350));
        Assert.That(ui.Ruler.NoteRanges, Is.Empty);
    }

    [AvaloniaTest]
    public async Task ARowGoesBackToItsMomentAndIsEditedWhereItIs()
    {
        await using var ui = await EditorWindow.OpenAsync("Rows");
        var session = ui.Editor.GetRequiredService<AgentReviewSession>();
        await session.AddAsync(session.Create(ui.Time, text: "First of all"));
        AgentTabViewModel tab = ui.Editor.FindToolTab<AgentTabViewModel>()!;
        // The agent works on while the user goes through the scene.
        ui.Workspace.Bridge.Script = (_, ct) => Task.Delay(Timeout.Infinite, ct);
        Task turn = tab.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => tab.CanStop);
        await session.AddAsync(session.Create(ui.Time, text: "Here"));
        await session.AddAsync(session.Create(MediaTime.FromSeconds(6), MediaTime.FromSeconds(8)));
        AgentReviewNotesBar bar = null!;
        await HeadlessTestHelpers.WaitUntilAsync(() => ui.Window.GetVisualDescendants().OfType<AgentReviewNotesBar>().SingleOrDefault() is { } found
            && (bar = found).GetVisualDescendants().OfType<Button>().Count(button => button.Name == "GoToNote") == 2);
        SkipMotion(ui);
        T Row<T>(int index, string name) where T : Control
            => bar.GetVisualDescendants().OfType<T>().Where(control => control.Name == name).ElementAt(index);

        ui.Clock.Seek(MediaTime.FromSeconds(1));
        HeadlessTestHelpers.Click(Row<Button>(1, "GoToNote"), move: true, ticks: 3);
        await HeadlessTestHelpers.WaitUntilAsync(() => ui.Clock.CurrentTime.Value == MediaTime.FromSeconds(6));
        HeadlessTestHelpers.Click(Row<Button>(0, "GoToNote"), move: true, ticks: 3);
        await HeadlessTestHelpers.WaitUntilAsync(() => ui.Clock.CurrentTime.Value == ui.Time);

        HeadlessTestHelpers.Click(Row<Button>(1, "EditNote"), move: true, ticks: 5);
        TextBox box = Row<TextBox>(1, "EditedNote");
        await HeadlessTestHelpers.WaitUntilAsync(() => box.IsFocused);
        ui.Capture("7-row-edited");
        ui.Window.KeyTextInput("Shorter");
        ui.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        HeadlessTestHelpers.Render(3);
        Assert.That(ui.Notes.Select(note => note.Text), Is.EqualTo(new[] { "Here", "Shorter" }));

        HeadlessTestHelpers.Click(Row<Button>(0, "EditNote"), move: true, ticks: 5);
        await HeadlessTestHelpers.WaitUntilAsync(() => Row<TextBox>(0, "EditedNote").IsFocused);
        ui.Window.KeyTextInput("Not this");
        Compose(Row<TextBox>(0, "EditedNote"), "変換");
        ui.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Assert.That(tab.Notes[0].IsEditing, Is.True, "Enter belongs to the input method.");
        Compose(Row<TextBox>(0, "EditedNote"), null);
        ui.Window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        HeadlessTestHelpers.Render(3);
        Assert.That(ui.Notes.Select(note => note.Text), Is.EqualTo(new[] { "Here", "Shorter" }));
        Assert.That((tab.Notes[0].IsEditing, tab.ShowEscapeStopHint), Is.EqualTo((false, false)), "The key ends the edit and does not ask to stop the turn.");

        HeadlessTestHelpers.Click(Row<Button>(0, "RemoveNote"), move: true, ticks: 3);
        Assert.That(tab.Notes.Select(item => (item.Number, item.Text)), Is.EqualTo(new[] { (1, "Shorter") }));
        SkipMotion(ui);
        HeadlessTestHelpers.Click(bar.RemoveAllNotes, move: true, ticks: 3);
        Assert.That((tab.HasNotes, ui.Notes.Length), Is.EqualTo((false, 0)));
        await tab.StopAsync();
        await turn;
    }

    [AvaloniaTest]
    public async Task AMessageWaitsForANoteWhosePictureIsStillDrawn()
    {
        await using var ui = await EditorWindow.OpenAsync("Hurry");
        var session = ui.Editor.GetRequiredService<AgentReviewSession>();
        await session.AddAsync(session.Create(ui.Time, text: "First"));
        AgentTabViewModel tab = ui.Editor.FindToolTab<AgentTabViewModel>()!;
        AgentTurnRequest? sent = null;
        ui.Workspace.Bridge.Script = (request, _) =>
        {
            sent = request;
            return Task.CompletedTask;
        };
        var picture = new TaskCompletionSource<AgentAttachedFile?>();
        _ = session.AddAsync(session.Create(ui.Time, text: "Second"), picture.Task);
        _ = session.AddAsync(session.Create(ui.Time, text: "Third"));
        _ = session.AddAsync(session.Create(ui.Time, text: "Fourth"), ui.Workspace.Host.SaveFrameImageAsync([1], default)!);
        Assert.That((ui.Notes.Length, tab.Notes.Count), Is.EqualTo((4, 1)), "The preview shows them at once.");
        Task sending = tab.SendAsync();
        HeadlessTestHelpers.Render(5);
        Assert.That(sent, Is.Null);

        // They can be edited there meanwhile.
        session.SetText(ui.Notes[2].Id, " Third, but later ");
        session.Remove(ui.Notes[3].Id);
        Assert.That(ui.Notes.Select(note => note.Text), Is.EqualTo(new[] { "First", "Second", "Third, but later" }));
        picture.SetResult(null);
        await sending;
        Assert.That(sent!.Notes!.Select(note => note.Text), Is.EqualTo(new[] { "First", "Second", "Third, but later" }));
        Assert.That(Pictures(ui), Is.Empty);

        // Another thread that the user turns to meanwhile is not sent in its place.
        sent = null;
        picture = new();
        _ = session.AddAsync(session.Create(ui.Time, text: "Fifth"), picture.Task);
        tab.Prompt = "Go on";
        sending = tab.SendAsync();
        await tab.NewThreadAsync();
        tab.Prompt = "Not yet";
        picture.SetResult(null);
        await sending;
        Assert.That((sent, tab.Prompt, tab.Notes.Single().Text), Is.EqualTo(((AgentTurnRequest?)null, "Not yet", "Fifth")));
    }

    [AvaloniaTest]
    public async Task AMarkerGoesToTheAgentAsANoteOnItsPoint()
    {
        await using var ui = await EditorWindow.OpenAsync("Markers");
        var pin = new SceneMarker(ui.Time, "Look") { Position = { Value = new(460, 240) }, Note = { Value = "Slower" } };
        ui.Scene.Markers.Add(pin);
        var onTitle = new ElementMarker(MediaTime.FromSeconds(2), "Beat");
        ui.Title.Markers.Add(onTitle);
        await ui.RenderPreviewAsync();

        Rect head = ui.Player.markerOverlay.GetHeadBounds(pin)!.Value;
        ui.Click(ui.Player.markerOverlay.TranslatePoint(head.Center, ui.Window)!.Value);
        Button? send = null;
        await HeadlessTestHelpers.WaitUntilAsync(() => (send = ui.Popups<Button>().FirstOrDefault(button => button.Name == "SendToAgentButton")) is not null);
        ui.Capture("8-marker");
        HeadlessTestHelpers.Click(send!, move: true, ticks: 3);
        await HeadlessTestHelpers.WaitUntilAsync(() => ui.Notes.Length == 1);
        AgentReviewSession.SenderOf(ui.Editor, onTitle)!();
        await HeadlessTestHelpers.WaitUntilAsync(() => ui.Notes.Length == 2);

        Assert.Multiple(() =>
        {
            Assert.That(ui.Notes.Select(note => (note.StartSeconds, note.Text, note.Elements![0].Name)),
                Is.EqualTo(new[] { (2.4, "Slower", "Sphere"), (1.0, "Beat", "Title") }));
            Assert.That(ui.Notes[0].Region, Is.EqualTo(new AgentNoteRegion(460, 240, 0, 0)), "The point stays, which the marker was put on.");
            Assert.That(ui.Scene.Markers, Has.Count.EqualTo(1));
        });
        TestShell.Editor.AgentWorkspaceHost = null;
        Assert.That((object?)AgentReviewSession.SenderOf(ui.Editor, pin), Is.Null);
    }

    // Lets the rows move into place.
    private static void SkipMotion(EditorWindow ui)
    {
        HeadlessTestHelpers.Settle();
        FrameClock.SkipMotion(ui.Window);
    }

    private static bool Near(AgentNoteRegion a, AgentNoteRegion b)
        => Math.Abs(a.X - b.X) < 1.5 && Math.Abs(a.Y - b.Y) < 1.5 && Math.Abs(a.Width - b.Width) < 1.5 && Math.Abs(a.Height - b.Height) < 1.5;

    private static (int R, int G, int B) PixelAt(Bitmap picture, int x, int y)
    {
        using Bitmap bgra = picture.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Premul, BitmapColorSpace.Srgb);
        Span<byte> pixel = bgra.GetRow(y).Slice(x * 4, 4);
        return (pixel[2], pixel[1], pixel[0]);
    }

    // The blue of the marks, which JPEG changes a little.
    private static bool IsMark(Bitmap picture, int x, int y) => PixelAt(picture, x, y) is { R: < 90, B: > 180 };

    private static string[] Pictures(EditorWindow ui)
        => Directory.GetFiles(ui.Workspace.Root, "frame-*", SearchOption.AllDirectories);

    private static Task WaitForEditorAsync(Func<AgentNoteFlyout?> flyout)
        => HeadlessTestHelpers.WaitUntilAsync(() => flyout()?.Editor.NoteBox.IsFocused == true, message: "The note's editor did not open.");

    private static async Task WriteAsync(AgentNoteFlyout flyout, string text)
    {
        Press(flyout, text, PhysicalKey.Enter);
        await HeadlessTestHelpers.WaitUntilAsync(() => !flyout.IsOpen);
    }

    // What an input method has not put into the text yet.
    private static void Compose(TextBox box, string? text)
        => box.GetVisualDescendants().OfType<TextPresenter>().Single().PreeditText = text;

    private static void Press(AgentNoteFlyout flyout, string text, PhysicalKey key)
    {
        TopLevel top = TopLevel.GetTopLevel(flyout.Editor)!;
        if (text.Length > 0) top.KeyTextInput(text);
        top.KeyPressQwerty(key, RawInputModifiers.None);
    }

    // An editor in its window with a title and a ball before a backdrop, and an agent that a script stands in for.
    private sealed class EditorWindow : IAsyncDisposable
    {
        public required AgentEditorTestWorkspace Workspace { get; init; }
        public required Scene Scene { get; init; }
        public required EditViewModel Editor { get; init; }
        public required Window Window { get; init; }
        public required Element Backdrop { get; init; }
        public required Element Sphere { get; init; }
        public required Element Title { get; init; }
        public MediaTime Time { get; } = MediaTime.FromSeconds(3.4);
        public IEditorClock Clock => Editor.GetRequiredService<IEditorClock>();
        public PlayerView Player => Window.GetVisualDescendants().OfType<PlayerView>().Single();
        public TimelineTabView Timeline => Window.GetVisualDescendants().OfType<TimelineTabView>().Single();
        public TimelineScale Ruler => Timeline.FindControl<TimelineScale>("Scale")!;
        public System.Collections.Immutable.ImmutableArray<AgentReviewNote> Notes => Editor.GetRequiredService<AgentReviewSession>().Notes.Value;

        public static async Task<EditorWindow> OpenAsync(string name)
        {
            TestGpu.RequireAnyDevice();
            var (_, scene, editor) = await TestShell.OpenNewSceneAsync(name, 640, 360, duration: MediaTime.FromSeconds(12));
            var workspace = new AgentEditorTestWorkspace("agent-notes");
            scene.Start.Value = MediaTime.FromSeconds(1);
            var ui = new EditorWindow
            {
                Workspace = workspace,
                Scene = scene,
                Editor = editor,
                Backdrop = Add(scene, "Backdrop", new RectShape { Width = { Value = 640 }, Height = { Value = 360 } }, "#1D2540", 0, 0),
                Sphere = Add(scene, "Sphere", new EllipseShape { Width = { Value = 120 }, Height = { Value = 120 } }, "#E5855D", 170, 60),
                Title = Add(scene, "Title", new RectShape { Width = { Value = 260 }, Height = { Value = 40 } }, "#F4F6FB", -170, -140),
                Window = new Window { Content = new EditView { DataContext = editor }, Width = 1440, Height = 900, RequestedThemeVariant = ThemeVariant.Dark }
            };
            ui.Clock.Seek(ui.Time);
            ui.Window.Show();
            HeadlessTestHelpers.Render(5);
            await ui.RenderPreviewAsync();
            TimelineTestHost.WaitForHitTest(ui.Window, ui.Player.framePanel, ui.OnFrame(80, 40));
            return ui;
        }

        private static Element Add(Scene scene, string name, Shape shape, string color, float x, float y)
        {
            shape.Fill.Value = new SolidColorBrush(Color.Parse(color));
            shape.Transform.Value = new TranslateTransform { X = { Value = x }, Y = { Value = y } };
            var element = new Element
            {
                Name = { Value = name },
                Length = { Value = MediaTime.FromSeconds(13) },
                ZIndex = { Value = scene.Children.Count },
                Uri = new Uri(Path.Combine(Path.GetDirectoryName(scene.Uri!.LocalPath)!, $"{Guid.NewGuid():N}.belm"))
            };
            element.AddObject(shape);
            scene.Children.Add(element);
            return element;
        }

        public Point OnFrame(double x, double y)
        {
            Control image = Player.image;
            return image.TranslatePoint(new Point(x * image.Bounds.Width / 640, y * image.Bounds.Height / 360), Window)!.Value;
        }

        public Point OnRuler(double x) => Ruler.TranslatePoint(new Point(x, 12), Window)!.Value;

        public IEnumerable<T> Popups<T>() where T : Control
            => Window.OpenedPopups.Select(popup => popup.Child).OfType<Visual>().SelectMany(child => child.GetVisualDescendants().OfType<T>());

        public void Click(Point at) => Drag(at);

        public void Drag(params Point[] path)
        {
            Window.MouseMove(path[0]);
            Window.MouseDown(path[0], MouseButton.Left);
            foreach (Point point in path[1..])
                Window.MouseMove(point, RawInputModifiers.LeftMouseButton);
            Window.MouseUp(path[^1], MouseButton.Left);
            HeadlessTestHelpers.Render(3);
        }

        public async Task RenderPreviewAsync()
        {
            var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using IDisposable subscription = Editor.Player.AfterRendered.Take(1).Subscribe(_ => rendered.TrySetResult());
            Editor.Player.QueuePreviewRender();
            await rendered.Task.WaitAsync(TestLimits.Hang);
            HeadlessTestHelpers.Render(3);
        }

        public void Capture(string name) => HeadlessCapture.SaveIfRequested(Window, nameof(AgentReviewNotesTests), name);

        public async ValueTask DisposeAsync()
        {
            foreach (var popup in Window.OpenedPopups.ToArray()) popup.Close();
            Window.Close();
            await Workspace.DisposeAsync();
        }
    }
}
